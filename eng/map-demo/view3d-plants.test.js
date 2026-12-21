// ADR 0082: the plants' baked light on the page: the grids' texture coordinates against the server's packing, the shade, the shader
// patch and the loader plugin, with stand-ins for three's classes.
import assert from 'node:assert/strict';
import test from 'node:test';
import {AMBIENT_ATTRIBUTE, GRID_ATTRIBUTE, MODE_GRID, MODE_INSTANCE, SAMPLE_ATTRIBUTE, applyPlantLight, coverageMips, decodeLocal, gridCoordinate,
  patchShader, plantLightInfo, plantLightPlugin, plantLightUniforms, plantShade, preserveCoverage, WATER_ATTRIBUTE} from './view3d-plants.js';

// The server's packing (PlantContent.Write): slot s at texels (side (s mod columns), side (s div columns)), x fastest, then y, then z slices; a grid's own
// bytes ((z side + y) side + x) 4.
function pack(grids, side) {
  const columns = Math.ceil(Math.sqrt(grids.length)), rows = Math.ceil(grids.length / columns);
  const width = columns * side, height = rows * side, texels = new Uint8Array(width * height * side * 4);
  grids.forEach((grid, s) => {
    const x0 = s % columns * side, y0 = Math.floor(s / columns) * side;
    for (let z = 0; z < side; z++) for (let y = 0; y < side; y++)
      texels.set(grid.subarray(4 * ((z * side + y) * side), 4 * ((z * side + y) * side + side)), 4 * ((z * height + y0 + y) * width + x0));
  });
  return {texels, layout: {columns, rows, side}, width, height};
}

test('a grid cell\'s centre reads its own texel of its own slot, as the server packed it', () => {
  const side = 4, count = 11, box = [-2, 0, -3, 2, 9, 3];
  const grids = Array.from({length: count}, (_, s) => Uint8Array.from({length: 4 * side ** 3}, (_, k) => (s * 37 + k * 11) % 256));
  const {texels, layout, width, height} = pack(grids, side);
  assert.deepEqual(layout, {columns: 4, rows: 3, side});
  for (let s = 0; s < count; s++)
    for (let z = 0; z < side; z++) for (let y = 0; y < side; y++) for (let x = 0; x < side; x++) {
      const local = [0, 1, 2].map(k => box[k] + ([x, y, z][k] + 0.5) * (box[k + 3] - box[k]) / side);
      const [u, v, w] = gridCoordinate(local, box, s, layout);
      // Nearest texel of the coordinate: what linear filtering returns exactly at a texel centre.
      const i = Math.floor(u * width), j = Math.floor(v * height), k = Math.floor(w * side);
      const at = 4 * ((k * height + j) * width + i), own = 4 * ((z * side + y) * side + x);
      assert.deepEqual([...texels.subarray(at, at + 4)], [...grids[s].subarray(own, own + 4)], `slot ${s} cell ${x},${y},${z}`);
      // At a texel centre: the filter reads that texel alone.
      assert.ok(Math.abs(u * width - i - 0.5) < 1e-9 && Math.abs(v * height - j - 0.5) < 1e-9 && Math.abs(w * side - k - 0.5) < 1e-9);
    }
});

test('a point outside the box reads the slot\'s edge, never its neighbour\'s', () => {
  const layout = {columns: 3, rows: 2, side: 4}, box = [0, 0, 0, 4, 4, 4];
  for (const slot of [0, 1, 4, 5]) {
    const column = slot % 3, row = Math.floor(slot / 3);
    for (const local of [[-10, -10, -10], [99, 99, 99], [2, -1, 5]]) {
      const [u, v, w] = gridCoordinate(local, box, slot, layout);
      const x = u * 12 - column * 4, y = v * 8 - row * 4, z = w * 4;
      for (const c of [x, y, z]) assert.ok(c >= 0.5 - 1e-9 && c <= 3.5 + 1e-9, `slot ${slot} ${local}: ${[x, y, z]}`);
    }
  }
});

test('the shade is the sky-only light in shadow, the vertex light in full sun, and the local light added on top', () => {
  const full = [0.8, 0.7, 0.6], ambient = [0.2, 0.25, 0.3];
  assert.deepEqual(plantShade(full, ambient, [0, 0, 0, 1], 16), full);
  assert.deepEqual(plantShade(full, ambient, [0, 0, 0, 0], 16), ambient);
  const half = plantShade(full, ambient, [0, 0, 0, 0.5], 16);
  half.forEach((c, k) => assert.ok(Math.abs(c - (full[k] + ambient[k]) / 2) < 1e-12));
  // The local bytes hold the square root of the share over the range: 255 is the whole range, 128 about a quarter of it.
  assert.equal(decodeLocal(1, 16), 16);
  assert.ok(Math.abs(decodeLocal(128 / 255, 16) - 16 * (128 / 255) ** 2) < 1e-12);
  const lamp = plantShade(full, ambient, [64 / 255, 32 / 255, 0, 0], 16);
  assert.ok(lamp[0] > lamp[1] && lamp[1] > lamp[2] - 1e-12 && lamp[2] === ambient[2], `a warm lamp warms: ${lamp}`);
});

// three's chunks the patch needs, as MeshBasicMaterial's shaders hold them.
const VERTEX = '#include <common>\nvoid main() {\n#include <begin_vertex>\n#include <project_vertex>\n}';
const FRAGMENT = '#include <common>\nvoid main() {\nvec4 diffuseColor = vec4(1.0);\n#include <color_fragment>\n}';

test('the patch reads the grid by the model-frame position for a tree and the instance sample for a blade, in place of the vertex colour', () => {
  const tree = {vertexShader: VERTEX, fragmentShader: FRAGMENT};
  assert.equal(patchShader(tree, MODE_GRID), true);
  assert.match(tree.vertexShader, new RegExp(`attribute float ${GRID_ATTRIBUTE};`));
  assert.match(tree.vertexShader, new RegExp(`attribute vec4 ${AMBIENT_ATTRIBUTE};`));
  // The position before the instance matrix: the model's own frame, which the grid's box is in.
  assert.match(tree.vertexShader, /#include <begin_vertex>\nvAnaxAmbient = _ambient\.rgb;\nvAnaxLocal = position;/);
  assert.match(tree.fragmentShader, /uniform highp sampler3D anaxLightGrid;/);
  assert.match(tree.fragmentShader, /diffuseColor\.rgb \*= anaxPlantLight\(vColor\.rgb, vAnaxAmbient, anaxGridSample\(vAnaxLocal, vAnaxSlot\)\);/);
  assert.doesNotMatch(tree.fragmentShader, /#include <color_fragment>/);
  const blade = {vertexShader: VERTEX, fragmentShader: FRAGMENT};
  assert.equal(patchShader(blade, MODE_INSTANCE), true);
  assert.match(blade.vertexShader, new RegExp(`attribute vec4 ${SAMPLE_ATTRIBUTE};`));
  assert.doesNotMatch(blade.vertexShader, new RegExp(GRID_ATTRIBUTE));
  assert.match(blade.fragmentShader, /anaxPlantLight\(vColor\.rgb, vAnaxAmbient, vAnaxLight\)/);
  // A shader without the chunks is left alone.
  const other = {vertexShader: 'void main() {}', fragmentShader: FRAGMENT};
  assert.equal(patchShader(other, MODE_GRID), false);
  assert.equal(other.fragmentShader, FRAGMENT);
});

const JSON_OF = (grid = {bufferView: 7, side: 4, columns: 2, rows: 1, count: 2}) => ({
  extensions: {ANAX_plant_light: {localRange: 16, ...(grid ? {grid} : {})}},
  nodes: [
    {extensions: {ANAX_plant_light: {mode: 'grid', box: [-1, 0, -1, 1, 5, 1]}}},
    {extensions: {ANAX_plant_light: {mode: 'instance', box: [0, 0, 0, 1, 1, 1]}}},
    {},
  ],
});

test('a node\'s light: its mode, box and the content\'s grid layout; none where the content or node has none or it does not hold together', () => {
  const json = JSON_OF();
  assert.deepEqual(plantLightInfo(json, 0), {mode: MODE_GRID, box: [-1, 0, -1, 1, 5, 1], layout: {columns: 2, rows: 1, side: 4, bufferView: 7}, range: 16});
  assert.deepEqual(plantLightInfo(json, 1), {mode: MODE_INSTANCE, box: [0, 0, 0, 1, 1, 1], layout: null, range: 16});
  assert.equal(plantLightInfo(json, 2), null);
  assert.equal(plantLightInfo({nodes: json.nodes}, 0), null, 'no root extension: unlit');
  assert.equal(plantLightInfo(JSON_OF(null), 0), null, 'a grid node without the grid');
  assert.notEqual(plantLightInfo(JSON_OF(null), 1), null, 'a blade needs no grid');
});

// Stand-ins for three: only what the plugin and applyPlantLight touch.
class V3 { constructor(x = 0, y = 0, z = 0) { Object.assign(this, {x, y, z}); } }
class Texture3D {
  constructor(data, width, height, depth) { Object.assign(this, {data, width, height, depth, disposed: false}); }
  dispose() { this.disposed = true; }
}
const THREE = {Vector3: V3, Data3DTexture: Texture3D, RGBAFormat: 'rgba', UnsignedByteType: 'u8', LinearFilter: 'linear', ClampToEdgeWrapping: 'clamp', NoColorSpace: ''};
class Material {
  constructor(name) { this.name = name; this.userData = {}; }
  clone() { const m = new Material(this.name); m.cloneOf = this; return m; }
}
const geometryWith = names => ({getAttribute: name => (names.includes(name) ? {} : undefined)});
function instanced(names, material) {
  const mesh = {isObject3D: true, isInstancedMesh: true, geometry: geometryWith(names), material};
  mesh.traverse = f => f(mesh);
  return mesh;
}

test('the loader plugin reads the grids into one 3D texture, gives each lit node its own material and leaves the rest alone', async () => {
  const shared = new Material('leaves');
  const tree = instanced([AMBIENT_ATTRIBUTE, GRID_ATTRIBUTE, 'color'], shared);
  const blade = instanced([AMBIENT_ATTRIBUTE, SAMPLE_ATTRIBUTE, 'color'], shared);
  const plain = instanced(['color'], shared);
  const bytes = 2 * 4 * 1 * 4 * 4 * 4;
  const parser = {json: JSON_OF(), associations: new Map([[tree, {nodes: 0}], [blade, {nodes: 1}], [plain, {nodes: 2}], [shared, {materials: 0}]]),
    getDependency: async (kind, index) => { assert.equal(kind, 'bufferView'); assert.equal(index, 7); return new ArrayBuffer(bytes); }};
  const counts = {contents: 0, meshes: 0, grids: 0, bytes: 0};
  const plugin = plantLightPlugin(THREE, counts)(parser);
  await plugin.afterRoot({});
  assert.deepEqual(counts, {contents: 1, meshes: 2, grids: 2, bytes});
  const texture = tree.material.anaxLightGrid;
  assert.ok(texture instanceof Texture3D && texture.width === 8 && texture.height === 4 && texture.depth === 4 && texture.data.length === bytes);
  assert.equal(texture.minFilter, 'linear');
  assert.equal(texture.wrapR, 'clamp');
  // Each lit mesh has its own clone (the box is the species'); the unlit mesh keeps the shared material.
  assert.ok(tree.material !== shared && blade.material !== shared && tree.material !== blade.material);
  assert.equal(plain.material, shared);
  const light = tree.material.userData.anaxPlantLight;
  assert.equal(light.mode, MODE_GRID);
  assert.deepEqual({...light.uniforms.anaxBoxMin.value}, {x: -1, y: 0, z: -1});
  assert.deepEqual({...light.uniforms.anaxBoxSize.value}, {x: 2, y: 5, z: 2});
  assert.deepEqual({...light.uniforms.anaxGridLayout.value}, {x: 2, y: 1, z: 4});
  assert.equal(light.uniforms.anaxPlantLightOn, plantLightUniforms.anaxPlantLightOn, 'one switch for every material');
  assert.equal(blade.material.userData.anaxPlantLight.mode, MODE_INSTANCE);
  // The shader is patched at compile, with the material's uniforms.
  const shader = {vertexShader: VERTEX, fragmentShader: FRAGMENT, uniforms: {}};
  tree.material.onBeforeCompile(shader);
  assert.equal(shader.uniforms.anaxLightGrid.value, texture);
  assert.notEqual(tree.material.customProgramCacheKey(), blade.material.customProgramCacheKey());
});

test('a submerged plant\'s tint (ADR 0087) scales its sun and sky light, not its local light; white is the light as before', () => {
  const full = [0.8, 0.7, 0.6], ambient = [0.2, 0.25, 0.3], sample = [64 / 255, 32 / 255, 0, 0.6], water = [0.2, 0.5, 0.7];
  assert.deepEqual(plantShade(full, ambient, sample, 16, [1, 1, 1]), plantShade(full, ambient, sample, 16));
  const wet = plantShade(full, ambient, sample, 16, water), dry = plantShade(full, ambient, sample, 16);
  for (let c = 0; c < 3; c++) {
    const local = decodeLocal(sample[c], 16);
    assert.ok(Math.abs(wet[c] - ((dry[c] - local) * water[c] + local)) < 1e-12, `channel ${c}`);
  }
});

test('only a mesh with the water attribute reads it, in the shader and in its own program', () => {
  for (const mode of [MODE_GRID, MODE_INSTANCE]) {
    const dry = {vertexShader: VERTEX, fragmentShader: FRAGMENT};
    patchShader(dry, mode);
    assert.doesNotMatch(dry.vertexShader, new RegExp(WATER_ATTRIBUTE), 'no attribute without water');
    assert.doesNotMatch(dry.fragmentShader, /vAnaxWater/);
    const wet = {vertexShader: VERTEX, fragmentShader: FRAGMENT};
    assert.equal(patchShader(wet, mode, true), true);
    assert.match(wet.vertexShader, new RegExp(`attribute vec4 ${WATER_ATTRIBUTE};`));
    assert.match(wet.vertexShader, new RegExp(`vAnaxWater = ${WATER_ATTRIBUTE}\\.rgb;`));
    assert.match(wet.fragmentShader, /varying vec3 vAnaxWater;/);
    assert.match(wet.fragmentShader, /anaxPlantLight\(vColor\.rgb, vAnaxAmbient, [^;]*, vAnaxWater\);/);
    // The tint multiplies the sun-and-sky mix, before the local light is added.
    assert.match(wet.fragmentShader, /mix\(ambient, full, light\.a\) \* water \+ anaxLocalRange/);
  }
  const shared = new Material('leaves');
  const json = JSON_OF();
  const dry = instanced([AMBIENT_ATTRIBUTE, SAMPLE_ATTRIBUTE, 'color'], shared);
  const wet = instanced([AMBIENT_ATTRIBUTE, SAMPLE_ATTRIBUTE, WATER_ATTRIBUTE, 'color'], shared);
  assert.equal(applyPlantLight(THREE, dry, plantLightInfo(json, 1), null), true);
  assert.equal(applyPlantLight(THREE, wet, plantLightInfo(json, 1), null), true);
  assert.equal(dry.material.userData.anaxPlantLight.water, false);
  assert.equal(wet.material.userData.anaxPlantLight.water, true);
  assert.equal(dry.material.customProgramCacheKey(), `anax-plant-light-${MODE_INSTANCE}`, 'a dry node keeps its program');
  assert.notEqual(wet.material.customProgramCacheKey(), dry.material.customProgramCacheKey());
  const shader = {vertexShader: VERTEX, fragmentShader: FRAGMENT, uniforms: {}};
  wet.material.onBeforeCompile(shader);
  assert.match(shader.vertexShader, new RegExp(`attribute vec4 ${WATER_ATTRIBUTE};`));
});

test('a content without the extension is not touched, and a grid texture no mesh takes is disposed', async () => {
  const shared = new Material('leaves');
  const mesh = instanced([AMBIENT_ATTRIBUTE, GRID_ATTRIBUTE], shared);
  await plantLightPlugin(THREE)({json: {nodes: [{}]}, associations: new Map([[mesh, {nodes: 0}]]), getDependency: () => assert.fail('no read')}).afterRoot({});
  assert.equal(mesh.material, shared);
  // The node says grid but its mesh lacks the slot attribute (a damaged content): unlit, and the texture freed.
  const bare = instanced([AMBIENT_ATTRIBUTE], shared);
  let made = null;
  const Spy = class extends Texture3D { constructor(...a) { super(...a); made = this; } };
  await plantLightPlugin({...THREE, Data3DTexture: Spy})({json: JSON_OF(), associations: new Map([[bare, {nodes: 0}]]),
    getDependency: async () => new ArrayBuffer(2 * 4 * 4 * 4 * 4)}).afterRoot({});
  assert.equal(bare.material, shared);
  assert.ok(made && made.disposed);
  assert.equal(applyPlantLight(THREE, bare, plantLightInfo(JSON_OF(), 0), null), false);
});

// A sparse leaf picture (about a quarter of its texels opaque, scattered as the species pictures' leaves are; a fixed random draw),
// boolean alpha as shipped.
function sparseLeaves(side) {
  const rgba = new Uint8Array(side * side * 4);
  let seed = 12345;
  const next = () => (seed = (Math.imul(seed, 1103515245) + 12345) >>> 0) / 2 ** 32;
  for (let i = 0; i < side * side; i++) rgba.set(next() < 0.25 ? [40, 120, 30, 255] : [0, 0, 0, 0], 4 * i);
  return rgba;
}
const covered = (data, cutoff) => { let n = 0; for (let k = 3; k < data.length; k += 4) if (data[k] / 255 >= cutoff) n++; return n / (data.length / 4); };

test('the leaves keep their coverage at the cutoff down the mip chain, where a plain box chain loses them', () => {
  const side = 64, cutoff = 0.5, rgba = sparseLeaves(side), target = covered(rgba, cutoff);
  assert.ok(target > 0.2 && target < 0.3, `${target}`);
  // The plain 2 x 2 box chain (what the GPU's generated mipmaps are): the scattered leaves fall under the cutoff and the crown vanishes.
  let box = Float32Array.from({length: side * side}, (_, i) => rgba[4 * i + 3] / 255), w = side;
  const boxCoverage = [];
  while (w > 1) {
    const n = w >> 1, next = new Float32Array(n * n);
    for (let y = 0; y < n; y++) for (let x = 0; x < n; x++)
      next[y * n + x] = (box[2 * y * w + 2 * x] + box[2 * y * w + 2 * x + 1] + box[(2 * y + 1) * w + 2 * x] + box[(2 * y + 1) * w + 2 * x + 1]) / 4;
    box = next; w = n;
    boxCoverage.push(box.filter(a => a >= cutoff).length / box.length);
  }
  assert.ok(boxCoverage[2] < 0.05 && boxCoverage[3] === 0, `the box chain keeps ${boxCoverage}`);
  const levels = coverageMips(rgba, side, side, cutoff);
  assert.deepEqual(levels.map(l => [l.width, l.height]), [[32, 32], [16, 16], [8, 8], [4, 4], [2, 2], [1, 1]]);
  // Every level with at least 16 texels holds level 0's share within a tenth (a level's alpha comes in steps, so its coverage does too); the 2 x 2 and
  // 1 x 1 levels hold what their texel count allows.
  for (const level of levels.filter(l => l.width * l.height >= 16))
    assert.ok(Math.abs(covered(level.data, cutoff) - target) <= 0.1, `${level.width}: ${covered(level.data, cutoff)} against ${target}`);
  // The colour is the leaves' (alpha-weighted), also in a texel the leaves miss, so no dark fringe filters in at the cut.
  for (const level of levels) for (let k = 0; k < level.data.length; k += 4) assert.deepEqual([...level.data.subarray(k, k + 3)], [40, 120, 30]);
});

test('a solid or empty picture keeps its alpha down the chain', () => {
  const side = 8, solid = new Uint8Array(side * side * 4).fill(255), empty = new Uint8Array(side * side * 4);
  for (const level of coverageMips(solid, side, side, 0.5)) assert.ok(level.data.every((v, k) => k % 4 !== 3 || v === 255));
  for (const level of coverageMips(empty, side, side, 0.5)) assert.ok(level.data.every((v, k) => k % 4 !== 3 || v === 0));
});

test('a plant picture is given the chain once, with three.js\'s generation off; without a canvas it keeps three.js\'s chain', () => {
  const side = 16, pixels = sparseLeaves(side);
  const image = {width: side, height: side};
  const texture = {image, mipmaps: [], generateMipmaps: true, needsUpdate: false, userData: {}};
  assert.equal(preserveCoverage(texture, 0.5), false, 'no OffscreenCanvas in node');
  assert.equal(texture.generateMipmaps, true);
  const saved = {OffscreenCanvas: globalThis.OffscreenCanvas, ImageData: globalThis.ImageData};
  let draws = 0;
  globalThis.OffscreenCanvas = class { getContext() { return {drawImage: () => { draws++; }, getImageData: () => ({data: pixels})}; } };
  globalThis.ImageData = class { constructor(data, width, height) { Object.assign(this, {data, width, height}); } };
  try {
    const fresh = {image, mipmaps: [], generateMipmaps: true, needsUpdate: false, userData: {}};
    assert.equal(preserveCoverage(fresh, 0.5), true);
    assert.equal(fresh.mipmaps[0], image);
    assert.deepEqual(fresh.mipmaps.slice(1).map(m => m.width), [8, 4, 2, 1]);
    assert.equal(fresh.generateMipmaps, false);
    assert.equal(fresh.needsUpdate, true);
    assert.equal(preserveCoverage(fresh, 0.5), true);
    assert.equal(draws, 1, 'a shared picture is read once');
  } finally {
    Object.assign(globalThis, saved);
  }
});
