import assert from 'node:assert/strict';
import test from 'node:test';
import {MultipleContentsPlugin} from './view3d-multicontent.js';
import {lostVariance} from './view3d-water.js';
import {causticDrawnTier, causticTier, createWaterPass, normalVariance, surfacePlanes, tileFrame} from './view3d-water-pass.js';
import {causticPatterns, causticUniforms, ladderCaustics} from './view3d-caustics.js';

// Stand-ins for the parts of three the pass's bookkeeping touches (it is given THREE, so Node can run it), and for the haze controller.
class Vec { constructor(...v) { this.v = v; } set(...v) { this.v = v; return this; } copy(o) { this.v = [...(o.v ?? [])]; return this; } }
const disposed = new Set();
class Material { constructor(params) { Object.assign(this, params); } dispose() { disposed.add(this); } }
const THREE = {Vector2: Vec, Vector3: Vec, Vector4: Vec, Matrix3: Vec, RawShaderMaterial: Material, DataTexture: class { dispose() {} }, GLSL3: '300 es', DoubleSide: 2,
  NearestFilter: 0, NoColorSpace: '', RGBAFormat: 0, FloatType: 0};
const haze = {parsed: () => null, textures: null, onWindow() {}, frame: () => ({})};

class Mesh {
  constructor(kind) { this.isMesh = true; this.userData = {anaxKind: kind}; this.material = new Material({name: `baked-${kind}`}); this.layers = {set: n => { this.layer = n; }}; }
  traverse(f) { f(this); }
}
class Group { constructor(...children) { this.children = children; } add(c) { this.children.push(c); } traverse(f) { f(this); for (const c of this.children) c.traverse(f); } }

test('the pass adopts a loaded model, makes one material per surface and shares one pane material it never disposes, and leaves the tile\'s own to the tile', () => {
  const pass = createWaterPass({haze, THREE});
  const surface = new Mesh('water'), pane = new Mesh('pane'), other = new Mesh('pane');
  const bakedSurface = surface.material, bakedPane = pane.material;
  const root = new Group(surface, pane, new Mesh('ocean'), new Group(other));
  pass.adopt(root);
  assert.equal(pass.count, 3);
  assert.equal(pass.materials, 2, 'the shared pane material and one surface material');
  assert.equal(pane.userData.anaxWaterShader, other.userData.anaxWaterShader, 'the panes share one material');
  assert.equal(surface.userData.anaxBaked, bakedSurface);
  pass.adopt(root);
  assert.equal(pass.count, 3, 'adopting twice holds each mesh once');
  const surfaceShader = surface.userData.anaxWaterShader, paneShader = pane.userData.anaxWaterShader;
  pass.release(root);
  assert.equal(pass.count, 0);
  assert.equal(pass.materials, 1);
  assert.ok(disposed.has(surfaceShader), 'the surface material made by the pass goes with its model');
  assert.ok(!disposed.has(paneShader), 'the shared pane material lives as long as the pass');
  assert.ok(!disposed.has(bakedSurface) && !disposed.has(bakedPane), 'the tile\'s own materials are the tile renderer\'s to dispose');
  assert.equal(surface.material, bakedSurface);
  pass.release(new Group(new Mesh('water')));
  assert.equal(pass.count, 0, 'a model never adopted releases nothing');
});

// ADR 0076 amended 2026-12-21: the range a deep tile states (the water primitive's extras, which the loader keeps as the geometry's userData).
test('the pass reads the depth range a water mesh\'s tile states into its material, and nothing that is not a depth', () => {
  const pass = createWaterPass({haze, THREE});
  for (const [stated, expected] of [[{anaximander: {depthRange: 251}}, 251], [{}, 0], [undefined, 0], [{anaximander: {depthRange: '251'}}, 0], [{anaximander: {depthRange: -3}}, 0],
    [{anaximander: {depthRange: 1e9}}, 0], [{anaximander: {depthRange: null}}, 0]]) {
    const surface = new Mesh('water');
    surface.geometry = {userData: stated};
    pass.adopt(new Group(surface));
    assert.equal(surface.userData.anaxWaterShader.uniforms.u_depthRange?.value, expected, JSON.stringify(stated));
    pass.release(surface);
    assert.equal('anaxRange' in surface.userData, false);
  }
});

// A renderer that follows 3DTilesRendererJS 0.5.5's order: the parse runs processTileModel and stores the scene unless aborted, and `load-model`
// fires only for a stored scene of a tile that was not dropped.
class Renderer {
  constructor() { this.listeners = {}; this.parsed = 0; }
  registerPlugin() {}
  addEventListener(type, f) { (this.listeners[type] ??= []).push(f); }
  dispatchEvent(event) { for (const f of this.listeners[event.type] ?? []) f(event); }
  async parseTile(buffer, tile, extension, url, signal) {
    this.parsed++;
    const scene = new Group(new Mesh('water'), new Mesh('pane'));
    if (signal?.aborted) return;
    tile.engineData.scene = scene;
  }
  async load(plugin, tile, signal) {
    await plugin.parseTile({multi: [new ArrayBuffer(1), new ArrayBuffer(1)]}, tile, 'glb', 'http://h/3d/a.glb?x=b', signal);
    if (!signal.aborted && tile.engineData.scene) this.dispatchEvent({type: 'load-model', scene: tile.engineData.scene, tile});
  }
}

// The same renderer, whose tile is dropped (its signal aborted) once its first content has parsed.
class Dropping extends Renderer {
  async parseTile(buffer, tile, extension, url, signal) { await super.parseTile(buffer, tile, extension, url, signal); signal.aborted = true; }
}

test('a multiple-contents tile dropped between its parses leaves nothing adopted; one that loads is adopted whole', async () => {
  for (const [Kind, expected] of [[Dropping, 0], [Renderer, 4]]) {
    const pass = createWaterPass({haze, THREE});
    const tiles = new Kind();
    const plugin = new MultipleContentsPlugin({Group});
    plugin.init(tiles);
    tiles.addEventListener('load-model', event => pass.adopt(event.scene));
    await tiles.load(plugin, {engineData: {scene: null}}, {aborted: false});
    assert.equal(pass.count, expected, Kind === Dropping ? 'nothing of the dropped tile is held' : 'both contents\' water and panes');
  }
});

// The bed trace's tile frame from a water quad's positions and drape coordinates (u east, v = 1 - north over the tile), in the glb's frame
// (east, up, -north) placed in the engine's world (the grid less its origin).
test('the tile frame of a water mesh is its square in grid metres, from its positions and drape coordinates', () => {
  const positions = [0, 20, 0, 256, 20, 0, 256, 20, -256, 0, 20, -256], uvs = [0, 1, 1, 1, 1, 0, 0, 0];
  const origin = {x: 255000, y: 255500};
  const toWorld = ([x, y, z]) => [256000 + x - origin.x, 256512 - z - origin.y, y];
  assert.deepEqual(tileFrame(positions, uvs, toWorld, origin), {x0: 256000, y0: 256512, size: 256});
  // A parent over 1024 m whose water covers only its north-east quarter: the frame is still the parent's square.
  const quarter = [512, 20, -512, 1024, 20, -512, 1024, 20, -1024, 512, 20, -1024], quv = [0.5, 0.5, 1, 0.5, 1, 0, 0.5, 0];
  assert.deepEqual(tileFrame(quarter, quv, toWorld, origin), {x0: 256000, y0: 256512, size: 1024});
  assert.equal(tileFrame([0, 0, 0], [0, 0], toWorld, origin), null);
  assert.equal(tileFrame([0, 0, 0, 1, 0, 0], [0.5, 0.5, 0.5, 0.5], toWorld, origin), null, 'no spread in the drape coordinates');
});

test('the glitter\'s lost-variance table is measured from the normal map the page loaded, and is empty where the image cannot be read', () => {
  const size = 4, rgba = new Uint8ClampedArray(size * size * 4);
  for (let i = 0; i < size * size; i++) rgba.set([100 + 7 * i, 160 - 5 * i, 250, 255], 4 * i);
  const canvas = {getContext: () => ({drawImage() {}, getImageData: () => ({data: rgba})})};
  const document = {createElement: () => canvas};
  const rgb = Uint8Array.from({length: size * size * 3}, (_, k) => rgba[4 * Math.floor(k / 3) + k % 3]);
  assert.deepEqual(normalVariance({width: size, height: size}, document), lostVariance(rgb, size));
  assert.deepEqual(normalVariance({width: 4, height: 2}, document), []);
  assert.deepEqual(normalVariance({width: size, height: size}, undefined), []);
  const tainted = {createElement: () => ({getContext: () => ({drawImage() {}, getImageData() { throw new Error('tainted'); }})})};
  assert.deepEqual(normalVariance({width: size, height: size}, tainted), []);
});

test('a water mesh\'s planes are its surfaces\' heights, the largest first, never the middle of its heights', () => {
  // A parent tile's merged water: a region's pond at 20 m (200 x 200 m) and a raised pool at 40 m (20 x 20 m) beside it; an earlier version took 30 m.
  const quad = (x0, y0, size, z) => [x0, y0, z, x0 + size, y0, z, x0 + size, y0 + size, z, x0, y0 + size, z];
  const positions = [...quad(300, 0, 20, 40), ...quad(0, 0, 200, 20)];
  const planes = surfacePlanes(positions, ([x, y, z]) => [x + 1000, y, z]);
  assert.deepEqual(planes.map(p => p.height), [20, 40]);
  assert.deepEqual([planes[0].x0, planes[0].x1, planes[1].x0], [1000, 1200, 1300]);
  assert.deepEqual(surfacePlanes([], p => p), []);
});

test('the caustic switch: it follows the reflection ladder or a pinned tier, swaps the normal map for the pattern array and defines the tier\'s CAUSTICS in every shader of the pass, the flat ocean\'s too', async () => {
  assert.deepEqual([true, 'on', 'auto', false, 'off', 'layers', 'fine', 'procedural', 'gain', null, undefined, 1].map(causticTier),
    ['auto', 'auto', 'auto', 'off', 'off', 'layers', 'fine', 'procedural', null, null, null, null]);
  // `best` and `full` draw every layer, `reduced` the finest, `off` the procedural lines.
  assert.deepEqual(['best', 'full', 'reduced', 'off'].map(ladderCaustics), ['layers', 'layers', 'fine', 'procedural']);
  assert.deepEqual(['best', 'reduced'].map(t => causticDrawnTier('fine', t, true)), ['fine', 'fine'], 'a pinned tier holds whatever the ladder does');
  assert.equal(causticDrawnTier('auto', 'best', false), 'off', 'nothing drawn without patterns');
  assert.equal(causticDrawnTier('off', 'best', true), 'off');
  const size = 16, rgb = new Uint8Array(size * size * 3);
  for (let y = 0; y < size; y++) for (let x = 0; x < size; x++) rgb.set([128 + 30 * Math.round(Math.sin(x * Math.PI / 4)), 128 + 30 * Math.round(Math.cos(y * Math.PI / 4)), 240], 3 * (y * size + x));
  const patterns = await causticPatterns(rgb, size, {sun: [0.2, 0.25, Math.sqrt(1 - 0.1025)], lean: [1, 1]});
  const pass = createWaterPass({haze, THREE});
  const surface = new Mesh('water');
  pass.adopt(new Group(surface));
  const flat = pass.oceanMaterial('flat', pass.uniforms), shaded = pass.oceanMaterial('ocean', pass.uniforms);
  const map = {name: 'normal'}, array = {texture: {name: 'array'}, patterns};
  const defined = () => [surface.userData.anaxWaterShader, flat, shaded].map(m => m.defines.CAUSTICS ?? 0);
  assert.deepEqual(pass.caustics, {tier: 'off', requested: 'auto', ladder: 'off', layer: false}, 'nothing drawn before the map');
  pass.setNormal(map, []);
  assert.deepEqual([pass.caustics.tier, pass.uniforms.u_normal.value], ['off', map], 'the map alone until the patterns are traced');
  pass.setCausticArray(array);
  assert.deepEqual(pass.caustics, {tier: 'procedural', requested: 'auto', ladder: 'off', layer: true}, 'the ladder starts at off: procedural');
  assert.equal(pass.uniforms.u_normal.value, array.texture);
  assert.deepEqual(defined(), [3, 3, 3]);
  const full = causticUniforms(patterns, 'layers');
  assert.deepEqual(pass.uniforms.u_causticFocal.value.v, full.focal, 'the procedural tier reads the layers\' uniforms');
  assert.deepEqual(pass.uniforms.u_causticTrace.value.v, [patterns.trace, size]);
  for (const [tier, code] of [['reduced', 2], ['full', 1], ['best', 1]]) {
    pass.setCausticLadder(tier);
    assert.equal(pass.caustics.tier, ladderCaustics(tier));
    assert.deepEqual(defined(), [code, code, code], tier);
  }
  assert.deepEqual(pass.uniforms.u_causticSpread.value.v, full.spread);
  assert.deepEqual(pass.uniforms.u_causticBlend.value.map(v => v.v), full.blend);
  pass.setCausticLadder('reduced');
  assert.deepEqual(pass.uniforms.u_causticWash.value.v, causticUniforms(patterns, 'fine').wash, 'the finest layer alone: no coarser layer washes it');
  assert.equal(pass.setCaustics('gain'), false, 'an unknown tier changes nothing');
  assert.equal(pass.setCaustics('layers'), true);
  assert.deepEqual([pass.caustics.tier, defined()], ['layers', [1, 1, 1]], 'pinned over the ladder');
  pass.setCausticLadder('off');
  assert.equal(pass.caustics.tier, 'layers');
  assert.equal(pass.setCaustics(false), true);
  assert.equal(pass.uniforms.u_normal.value, map, 'off: the 2D map, as before the bed caustics');
  assert.deepEqual(defined(), [0, 0, 0]);
  assert.equal(pass.caustics.tier, 'off');
  pass.setCaustics('auto');
  assert.deepEqual([pass.caustics.tier, defined()], ['procedural', [3, 3, 3]]);
  pass.setCausticArray(null);
  assert.deepEqual([pass.caustics.tier, pass.uniforms.u_normal.value], ['off', map], 'no patterns: the map alone');
  assert.deepEqual(defined(), [0, 0, 0]);
  pass.setNormal(null);
  pass.setCausticArray(array);
  assert.equal(pass.caustics.layer, false, 'no map, no array');
});
