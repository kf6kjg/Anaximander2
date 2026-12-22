import assert from 'node:assert/strict';
import test from 'node:test';
import {MultipleContentsPlugin} from './view3d-multicontent.js';
import {lostVariance} from './view3d-water.js';
import {causticDrawnTier, causticTier, createWaterPass, normalVariance, preparePropertyPictures, propertyPictures, surfacePlanes, tileFrame} from './view3d-water-pass.js';
import {causticPatterns, causticUniforms, ladderCaustics} from './view3d-caustics.js';

// Stand-ins for the parts of three the pass's bookkeeping touches (it is given THREE, so Node can run it), and for the haze controller.
class Vec { constructor(...v) { this.v = v; } set(...v) { this.v = v; return this; } copy(o) { this.v = [...(o.v ?? [])]; return this; } }
const disposed = new Set();
class Material { constructor(params) { this.userData = {}; Object.assign(this, params); } dispose() { disposed.add(this); } }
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

// `?water=hidden`: looking into a deep region without its water.
test('hidden draws no water surface or pane, of tiles loaded before or after, and any other mode brings them back', () => {
  const pass = createWaterPass({haze, THREE});
  const early = new Group(new Mesh('water'), new Mesh('pane')), late = new Group(new Mesh('water'), new Mesh('pane')), land = new Mesh('terrain');
  const seen = root => root.children.map(mesh => mesh.visible);
  early.add(land); land.visible = true;
  pass.adopt(early);
  assert.deepEqual(seen(early), [true, true, true]);
  pass.setMode('hidden');
  assert.equal(pass.mode, 'hidden');
  pass.adopt(late);
  assert.deepEqual([seen(early), seen(late)], [[false, false, true], [false, false]]);
  for (const mode of [true, 'nosun', false]) {
    pass.setMode(mode);
    assert.notEqual(pass.mode, 'hidden');
    assert.deepEqual([seen(early), seen(late)], [[true, true, true], [true, true]], String(mode));
    pass.setMode('hidden');
  }
  pass.release(late);
  assert.deepEqual(seen(late), [true, true], 'a released tile is left as it came');
});

// ADR 0095: shader programs are made in the background, and the pass draws what it drew until they are ready.
test('behind a gate nothing changes until its programs are ready, then all of it at once; asked once a frame, not at every switch', () => {
  const asked = [], open = new Set(), hazing = {...haze, on: true, mode: null};
  const gate = config => { asked.push(config); return open.has(config.ladder); };
  const pass = createWaterPass({haze: hazing, THREE, gate}), told = [], engine = {origin: {x: 0, y: 0}};
  pass.onCaustics(tier => told.push(tier));
  const surface = new Mesh('water');
  pass.adopt(new Group(surface));
  const defines = () => surface.userData.anaxWaterShader.defines;
  pass.setNormal({});
  pass.setCausticArray({texture: 'map alone', patterns: null});
  pass.setLadder('full', true);
  assert.deepEqual([asked.length, pass.ready, pass.active], [0, false, false], 'the switches only say what is wanted');
  pass.update(engine);
  assert.deepEqual(asked.splice(0), [{refract: true, mirroring: true, legs: true, tier: 'layers', ladder: 'full'}]);
  assert.deepEqual([pass.ready, pass.waiting.ladder, pass.config.ladder, told], [false, 'full', 'off', []]);
  open.add('full');
  pass.update(engine);
  assert.deepEqual([pass.ready, pass.waiting, pass.config.ladder, told], [true, null, 'full', ['layers']]);
  assert.deepEqual(Object.keys(defines()), ['REFRACT', 'MIRROR', 'LEGS', 'FIELD', 'CAUSTICS'], 'with the field\'s part, which is the program waited for');
  assert.deepEqual([pass.uniforms.u_normal.value, pass.uniforms.u_causticTrace.value.v[0], pass.caustics.tier, pass.caustics.layer], ['map alone', 0, 'off', false], 'no caustics before their patterns');
  asked.length = 0;
  pass.update(engine);
  assert.deepEqual(asked, [], 'a settled pass asks for nothing');

  // The ladder drops: the full tier's shaders and settings go on until the reduced one's are there.
  pass.setLadder('reduced', true);
  for (let i = 0; i < 3; i++) pass.update(engine);
  assert.deepEqual([asked.length, pass.config.ladder, defines().CAUSTICS, pass.mirroring], [3, 'full', 1, true]);
  // And back before they are: nothing waits any more.
  pass.setLadder('full', true);
  pass.update(engine);
  assert.deepEqual([pass.waiting, asked.length], [null, 3]);
  // A check's own switch does not wait.
  pass.setCaustics('procedural');
  pass.force();
  assert.deepEqual([defines().CAUSTICS, told.at(-1), pass.waiting], [3, 'procedural', null]);
  // A restored context: the tiles' own water until the programs are there again.
  open.clear();
  pass.restart();
  pass.update(engine);
  assert.deepEqual([pass.ready, pass.active, surface.material], [false, false, surface.userData.anaxBaked]);
});

test('a surface sheds the field\'s part of its shader, or takes it, only once the other program is ready', () => {
  const ready = new Set(), gate = Object.assign(() => true, {fielded: (material, defines) => ready.has('FIELD' in defines)});
  const pass = createWaterPass({haze, THREE, gate}), surface = new Mesh('water');
  pass.adopt(new Group(surface));
  const has = () => 'FIELD' in surface.userData.anaxWaterShader.defines, field = {top: 'top', levels: [{x0: 0, y0: 0, texel: 1, n: 8}], box: {}, height: 20};
  pass.bindField(() => null);
  assert.equal(pass.unfielded, 0, 'nothing is asked for before the pass draws');
  pass.update({origin: {x: 0, y: 0}});
  pass.bindField(() => null);
  assert.deepEqual([has(), pass.unfielded], [true, 2], 'this surface and the panes wait, and draw right: there is no field to find');
  assert.equal(surface.userData.anaxWaterShader.uniforms.u_field.value.v[2], 0);
  ready.add(false);
  pass.bindField(() => null);
  assert.deepEqual([has(), pass.unfielded], [false, 0]);
  surface.userData.anaxTop = 20;
  pass.bindField(() => field);
  assert.deepEqual([has(), pass.unfielded], [false, 2], 'with a field now, the bed alone until the program is there');
  ready.add(true);
  pass.bindField(() => field);
  assert.deepEqual([has(), pass.unfielded], [true, 0]);
  // A new config brings the field's program first (`programEntries`), whatever a surface was drawn with.
  ready.clear();
  ready.add(false);
  pass.bindField(() => null);
  pass.setLadder('best', true);
  pass.update({origin: {x: 0, y: 0}});
  assert.equal(has(), true);
  // No refraction: no field in any shader.
  pass.setRefraction(false);
  pass.update({origin: {x: 0, y: 0}});
  assert.deepEqual(surface.userData.anaxWaterShader.defines, {MIRROR: 1});
});

test('the programs asked for are the ones the pass then draws with', () => {
  const pass = createWaterPass({haze, THREE: {...THREE, Mesh: class {}, PlaneGeometry: class {}}, gate: () => true});
  const ocean = pass.oceanMaterial('ocean', {}), flat = pass.oceanMaterial('flat', {}), config = {refract: true, mirroring: true, legs: false, tier: 'fine', ladder: 'reduced'};
  const list = both => pass.programEntries(config, both).map(({key, defines}) => `${key}:${Object.entries(defines).join(' ')}`);
  assert.deepEqual(list(false), ['water:REFRACT,1 MIRROR,1 FIELD,1 CAUSTICS,2', 'ocean:REFRACT,1 MIRROR,1 CAUSTICS,2', 'pane:REFRACT,1 MIRROR,1 FIELD,1 CAUSTICS,2']);
  assert.deepEqual(list(true).slice(3), ['water:REFRACT,1 MIRROR,1 CAUSTICS,2', 'pane:REFRACT,1 MIRROR,1 CAUSTICS,2']);
  assert.deepEqual(pass.flatEntries(config).map(({key, material, defines}) => [key, material === flat, defines]), [['flat', true, {CAUSTICS: 2}]]);
  pass.setCaustics('fine');
  pass.setNormal({});
  pass.setCausticArray({texture: {}, patterns: null});
  pass.setLadder('reduced', true);
  pass.update({origin: {x: 0, y: 0}});
  const surface = new Mesh('water');
  pass.adopt(new Group(surface));
  const [water, sea, pane] = pass.programEntries(pass.config);
  assert.equal(JSON.stringify(surface.userData.anaxWaterShader.defines), JSON.stringify(water.defines), 'in the same order too: three.js builds its key from it');
  assert.equal(surface.userData.anaxWaterShader.fragmentShader, water.material.fragmentShader);
  assert.equal(JSON.stringify(ocean.defines), JSON.stringify(sea.defines));
  assert.equal(pane.material.name, 'anax-water-pane');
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

// ADR 0094. A water mesh whose property texture is `properties` over `textures`, its class declaring `defaults` ({lit: 1}, say).
function propertyMesh(textures, properties, defaults = {}) {
  const mesh = new Mesh('water');
  const declared = Object.fromEntries(['depth', 'lit', 'sun'].map(name => [name, {type: 'SCALAR', ...(name in defaults ? {default: defaults[name]} : {})}]));
  mesh.userData.structuralMetadata = {textures, schema: {classes: {water: {properties: declared}}}, textureAccessors: [{definition: {class: 'water', properties}}]};
  return mesh;
}
const FORMATS = {RedFormat: 1028, RGFormat: 1030, NoColorSpace: ''}, RGBA = 1023;
const at = (index, channel) => ({index, channels: [channel]});

test('a tile\'s properties read the same from one picture (before ADR 0094) and from a depth picture and a share picture, to the last bit', () => {
  const size = 16, texels = size * size, byte = (i, k) => (i * 2654435761 + k * 40503) >>> (7 + k) & 255;
  const channel = (k, everywhere) => Uint8Array.from({length: texels}, (_, i) => everywhere ?? byte(i, k));
  const picture = (...channels) => ({format: RGBA, channels});
  // The card's read: bilinear between texel centres with weights in 256ths, clamped at the edges, of the channels the format holds; a missing one is 0, alpha 1.
  const read = (texture, u, v) => {
    const held = {1028: 1, 1030: 2, 1023: 3}[texture.format], x = u * size - 0.5, y = v * size - 0.5, x0 = Math.floor(x), y0 = Math.floor(y);
    const texel = (c, i, j) => c[Math.min(Math.max(j, 0), size - 1) * size + Math.min(Math.max(i, 0), size - 1)], fx = Math.floor((x - x0) * 256), fy = Math.floor((y - y0) * 256);
    return [0, 1, 2].map(k => {
      const c = k < held ? texture.channels[k] : null;
      return c ? ((texel(c, x0, y0) * (256 - fx) + texel(c, x0 + 1, y0) * fx) * (256 - fy) + (texel(c, x0, y0 + 1) * (256 - fx) + texel(c, x0 + 1, y0 + 1) * fx) * fy) / 65536 / 255 : 0;
    }).concat(1);
  };
  const dot = (a, b) => a.reduce((sum, v, k) => sum + v * b[k], 0);
  for (const [name, lit, sun] of [['both vary'], ['lit all over', 255], ['no light at all', 0, 0], ['lit in no texel, all sun', 0, 255], ['no sun', undefined, 0]]) {
    const depth = channel(0), litShare = channel(1, lit), sunShare = channel(2, sun);
    const old = propertyMesh([null, picture(depth, litShare, sunShare)], {depth: at(1, 0), lit: at(1, 1), sun: at(1, 2)});
    const varying = [['lit', lit, litShare], ['sun', sun, sunShare]].filter(([, everywhere]) => everywhere === undefined);
    const now = propertyMesh([null, picture(depth), ...(varying.length ? [picture(...varying.map(([, , values]) => values))] : [])],
      {depth: at(1, 0), ...Object.fromEntries(varying.map(([key], k) => [key, at(2, k)]))},
      {...(lit === undefined ? {} : {lit: lit / 255}), ...(sun === undefined ? {} : {sun: sun / 255})});
    for (const mesh of [old, now]) preparePropertyPictures(FORMATS, mesh);
    assert.deepEqual(old.userData.structuralMetadata.textures.map(t => t?.format), [undefined, RGBA], 'a picture whose third channel is read keeps its four');
    assert.deepEqual(now.userData.structuralMetadata.textures.map(t => t?.format), [undefined, 1028, ...(varying.length ? [varying.length === 1 ? 1028 : 1030] : [])], `${name}: a byte a value`);
    const a = propertyPictures(old), b = propertyPictures(now);
    assert.equal(a.shares, a.depth);
    if (!varying.length) assert.equal(b.shares, b.depth, 'both stated: any bound texture\'s alpha will do');
    for (let k = 0; k < 400; k++) {
      const u = byte(k, 3) / 255 + k / 1e4, v = byte(k, 5) / 255 - k / 1e4, s = read(a.shares, u, v), t = read(b.shares, u, v);
      assert.deepEqual([read(b.depth, u, v)[0], dot(t, b.lit), dot(t, b.sun)], [read(a.depth, u, v)[0], dot(s, a.lit), dot(s, a.sun)], `${name} at ${u}, ${v}`);
    }
  }
});

test('the property pictures of older tiles and of odd ones: no sun share before the bed caustics, no picture without a depth', () => {
  const only = {format: RGBA}, before = propertyMesh([only], {depth: at(0, 0), lit: at(0, 1)});
  preparePropertyPictures(FORMATS, before);
  assert.equal(only.format, 1030, 'two channels are read');
  assert.deepEqual(propertyPictures(before), {depth: only, shares: only, lit: [0, 1, 0, 0], sun: [0, 0, 0, 0]});
  assert.equal(propertyPictures(propertyMesh([only], {lit: at(0, 1)})), null);
  assert.equal(propertyPictures(propertyMesh([], {depth: at(3, 0)})), null);
  assert.equal(propertyPictures(new Mesh('water')), null);
  preparePropertyPictures(FORMATS, new Mesh('water'));
  // The pass puts them in the surface's material.
  const pass = createWaterPass({haze, THREE}), surface = propertyMesh([only], {depth: at(0, 0), lit: at(0, 1)}, {sun: 1});
  pass.adopt(new Group(surface));
  const u = surface.userData.anaxWaterShader.uniforms;
  assert.deepEqual([u.u_propTex.value, u.u_shareTex.value, u.u_litMask.value.v, u.u_sunMask.value.v], [only, only, [0, 1, 0, 0], [0, 0, 0, 1]]);
  pass.release(surface);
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
