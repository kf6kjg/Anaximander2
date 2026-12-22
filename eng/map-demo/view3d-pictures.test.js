import assert from 'node:assert/strict';
import test from 'node:test';
import {BEHIND, BUSY, DECODERS, FRAME_TEXELS, PATIENCE_MS, STRIP_TEXELS, bitmapOptions, createPictures, pictureHeader, stripsOf, texturesOf} from './view3d-pictures.js';

const png = (width, height) => Uint8Array.from([0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, width >> 8, width & 255, 0, 0, height >> 8, height & 255, 8]);
const jpeg = (width, height, before = []) => Uint8Array.from([0xff, 0xd8, ...before, 0xff, 0xc0, 0, 17, 8, height >> 8, height & 255, width >> 8, width & 255, 3, 0, 0, 0]);

test('the header gives a PNG\'s and a JPEG\'s size, past the tables before a JPEG\'s frame, and nothing for anything else', () => {
  assert.deepEqual(pictureHeader(png(2048, 513)), {type: 'image/png', width: 2048, height: 513});
  assert.deepEqual(pictureHeader(jpeg(1024, 300)), {type: 'image/jpeg', width: 1024, height: 300});
  assert.deepEqual(pictureHeader(jpeg(700, 9, [0xff, 0xe0, 0, 4, 1, 2, 0xff, 0xff, 0xc4, 0, 5, 9, 9, 9])), {type: 'image/jpeg', width: 700, height: 9});
  for (const bytes of [[], [1, 2, 3], [0xff, 0xd8, 0xff, 0xd9], [0x52, 0x49, 0x46, 0x46, ...new Array(40).fill(0)], [0xff, 0xd8, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7]]) assert.equal(pictureHeader(Uint8Array.from(bytes)), null);
});

test('bitmaps are used only where the browser reads every option: one it does not know would change pixels silently', () => {
  const reading = (...names) => (blob, options) => { for (const name of names) void options[name]; return Promise.reject(new Error('empty')); };
  assert.deepEqual(bitmapOptions(reading('premultiplyAlpha', 'colorSpaceConversion', 'imageOrientation')), {premultiplyAlpha: 'none', colorSpaceConversion: 'none'});
  assert.equal(bitmapOptions(reading('premultiplyAlpha')), null);
  assert.equal(bitmapOptions(reading()), null);
  assert.equal(bitmapOptions(null), null);
  assert.equal(bitmapOptions(() => { throw new TypeError('no options here'); }), null);
});

test('the strips cover every row once', () => {
  for (const [w, h] of [[2048, 2048], [2048, 1], [1, 5000], [300, 7], [16384, 100], [1024, 1023]]) {
    let next = 0;
    for (const [y, rows] of stripsOf(w, h)) { assert.equal(y, next); assert.ok(rows > 0 && (rows * w <= STRIP_TEXELS || rows === 1)); next += rows; }
    assert.equal(next, h);
  }
  assert.equal(stripsOf(64, 64).length, 1);
});

/** Stand-ins for three.js, the card and the browser's decoder; `frames` are the page's, drawn by hand. */
function setup({extensions = ['EXT_texture_compression_bptc'], transcode = null, missing = null, options = {premultiplyAlpha: 'none', colorSpaceConversion: 'none'}, refuse = () => false, refuseWhole = () => false, exact = true, busy = () => false} = {}) {
  const log = [], frames = [], open = new Set(), signalled = {all: true};
  let time = 0, handles = 0, most = 0;
  const image = (size, bitmap) => { const made = {width: size.width, height: size.height, ...(bitmap ? {close() { log.push('close'); open.delete(made); }} : {})}; open.add(made); most = Math.max(most, open.size); return made; };
  class Source { constructor(data) { this.data = data; this.dataReady = true; } }
  class Texture {
    constructor(data) { Object.assign(this, {isTexture: true, source: new Source(data), userData: {}, format: 'rgba', type: 'byte', generateMipmaps: true, minFilter: 'mips', mipmaps: []}); }
    get image() { return this.source.data; }
    clone() { return Object.assign(new Texture(), {...this, userData: {...this.userData}, source: this.source}); }
  }
  class CompressedTexture extends Texture {
    constructor(mipmaps, width, height, format, type) { super({width, height}); Object.assign(this, {isCompressedTexture: true, mipmaps, format, type, generateMipmaps: false}); }
  }
  const gl = {compressedTexSubImage2D: (target, level, x, y, w, h, format, data) => log.push(`blocks ${level}: ${y}+${h} ${data.byteLength} as ${format.toString(16)}`), RGBA: 1, RG: 2, RED: 3, SIGNALED: 1, UNPACK_SKIP_ROWS: 'skip', lost: false, isContextLost: () => gl.lost, flush() {}, deleteSync() {}, fenceSync: () => ({}), getSyncParameter: () => (signalled.all ? 1 : 0),
    texSubImage2D: (target, level, x, y, w, h, format, type, from) => { if (ArrayBuffer.isView(from)) { log.push(`texels ${level}: ${y}+${h} ${from.byteLength}`); return; } assert.ok(open.has(from), 'a picture already let go'); log.push(`strip ${y}+${h}`); }, generateMipmap: () => log.push('mips')};
  const properties = new Map();
  const transcoder = {missing, transcode: (buffer, target) => { log.push(`transcode ${buffer.byteLength} to ${target}`); return transcode(target); }};
  const renderer = {extensions: {has: name => extensions.includes(name)}, getContext: () => gl, state: {bindTexture() {}, unbindTexture() {}, pixelStorei() {}}, properties: {get: texture => properties.get(texture) ?? {}},
    initTexture(texture) { properties.set(texture, {__webglTexture: ++handles}); log.push(texture.source.dataReady ? 'whole' : 'allocate'); }};
  const pictures = createPictures({transcoder, THREE: {Texture, CompressedTexture, RGBA_BPTC_Format: 'bc7', RGBAFormat: 'rgba', RGFormat: 'rg', RedFormat: 'red', UnsignedByteType: 'byte', NearestFilter: 'nearest', LinearFilter: 'linear'}, renderer, options, busy, exact: async () => exact,
    decode: async blob => { if (refuse()) throw new Error('no'); return image(pictureHeader(new Uint8Array(await blob.arrayBuffer())), true); },
    decodeWhole: async blob => { if (refuseWhole()) throw new Error('not at all'); return image(pictureHeader(new Uint8Array(await blob.arrayBuffer())), false); },
    frame: run => frames.push(run), now: () => time});
  const load = bytes => new Promise((done, failed) => pictures.loader.parse(bytes.buffer, done, failed));
  const model = (...textures) => { const meshes = textures.map(texture => ({material: {map: texture}, userData: {}})); return {meshes, traverse: visit => meshes.forEach(visit)}; };
  const rest = async () => { for (let i = 0; i < 20; i++) await new Promise(resolve => setImmediate(resolve)); };
  const draw = async (n = 1) => { for (let i = 0; i < n; i++) { await rest(); time += 16; for (const run of frames.splice(0)) run(); } await rest(); };
  return {pictures, gl, log, load, model, draw, rest, signalled, open, frames, Texture, get most() { return most; }, turn: ms => { time += ms; }};
}

test('a picture is known by its size at once, and uploaded in strips over the frames, then let go', async () => {
  const s = setup(), texture = await s.load(png(2048, 2048));
  assert.deepEqual([texture.image, texture.source.dataReady, s.open.size], [{width: 2048, height: 2048}, false, 0]);
  let done = false;
  const upload = s.pictures.upload(s.model(texture)).then(() => { done = true; });
  await s.draw(1);
  assert.deepEqual(s.log.splice(0), ['allocate', 'strip 0+256', 'strip 256+256', 'strip 512+256'], `${FRAME_TEXELS} texels a frame`);
  assert.deepEqual([done, s.pictures.pending], [false, 1], 'the tile is not loaded while its picture is on the way');
  await s.draw(3);
  await upload;
  assert.deepEqual(s.log, ['strip 768+256', 'strip 1024+256', 'strip 1280+256', 'strip 1536+256', 'strip 1792+256', 'mips', 'close']);
  assert.deepEqual([texture.image, texture.source.dataReady, s.open.size, s.pictures.uploaded, s.pictures.pending], [{width: 2048, height: 2048}, false, 0, 1, 0]);
  await s.pictures.upload(s.model(texture)); // nothing left to do
});

test('textures that share a picture are all filled before it is let go, and few pictures are decoded at a time', async () => {
  const s = setup(), first = await s.load(png(64, 64)), second = first.clone();
  second.format = 'red';
  second.minFilter = 'linear';
  const upload = s.pictures.upload(s.model(first, second));
  await s.draw(3);
  await upload;
  assert.deepEqual(s.log, ['allocate', 'allocate', 'strip 0+64', 'mips', 'strip 0+64', 'close']);
  const many = [];
  for (let i = 0; i < 12; i++) many.push(await s.load(png(1024, 1024)));
  const all = s.pictures.upload(s.model(...many));
  await s.draw(40);
  await all;
  assert.ok(s.most <= DECODERS, `${s.most} decoded at once`);
  assert.equal(s.open.size, 0);
});

test('no more is sent than the GPU process keeps up with, less around new programs, unless its fences say nothing for long', async () => {
  let busy = true;
  const s = setup({busy: () => busy}), upload = s.pictures.upload(s.model(await s.load(png(2048, 2048)), await s.load(png(2048, 2048))));
  s.signalled.all = false;
  const strips = () => s.log.filter(line => line.startsWith('strip')).length;
  await s.draw(10);
  assert.equal(strips(), 3 * BUSY);
  busy = false;
  await s.draw(10);
  assert.equal(strips(), 3 * BEHIND, 'held back');
  s.turn(PATIENCE_MS);
  await s.draw(1);
  assert.equal(strips(), 9);
  s.signalled.all = true;
  await s.draw(5);
  await upload;
});

test('a tile dropped while its pictures decode or upload lets them go and waits for nothing more', async () => {
  const s = setup();
  let alive = true;
  const textures = [];
  for (let i = 0; i < 6; i++) textures.push(await s.load(png(2048, 2048)));
  const upload = s.pictures.upload(s.model(...textures), () => alive);
  await s.draw(1);
  alive = false;
  const strips = s.log.filter(line => line.startsWith('strip')).length;
  await s.draw(4);
  await upload;
  assert.equal(s.log.filter(line => line.startsWith('strip')).length, strips, 'nothing more is sent');
  assert.deepEqual([s.open.size, s.pictures.pending, s.frames.length], [0, 0, 0]);
});

test('without the options an image element decodes, and three.js uploads the picture whole', async () => {
  const s = setup({options: null}), texture = await s.load(jpeg(2048, 2048)), upload = s.pictures.upload(s.model(texture));
  await s.draw(3);
  await upload;
  assert.deepEqual(s.log, ['whole']);
  assert.deepEqual([s.pictures.background, texture.image, texture.source.dataReady], [false, {width: 2048, height: 2048}, false]);
});

test('a browser that takes the options and does not keep to them is found out before the first picture', async t => {
  t.mock.method(console, 'info', () => {});
  const s = setup({exact: false});
  assert.equal(s.pictures.background, true);
  const upload = s.pictures.upload(s.model(await s.load(png(64, 64)), await s.load(png(64, 64))));
  await s.draw(3);
  await upload;
  assert.deepEqual([s.log, s.pictures.background], [['whole', 'whole'], false]);
});

test('a picture the bitmap decoder refuses goes to the image element; one nobody can decode is taken off its material', async t => {
  t.mock.method(console, 'warn', () => {});
  const refused = setup({refuse: () => true}), texture = await refused.load(png(64, 64)), upload = refused.pictures.upload(refused.model(texture));
  await refused.draw(3);
  await upload;
  assert.deepEqual(refused.log, ['whole']);
  const broken = setup({refuse: () => true, refuseWhole: () => true}), model = broken.model(await broken.load(png(64, 64)), await broken.load(png(32, 32)));
  await broken.pictures.upload(model);
  assert.deepEqual(model.meshes.map(mesh => mesh.material.map), [null, null], 'as the glTF loader leaves out a picture it cannot load');
  await assert.rejects(broken.load(Uint8Array.from([1, 2, 3, 4])));
});

test('a lost context ends the uploads without an error, for the page to load its tiles again', async () => {
  const s = setup(), upload = s.pictures.upload(s.model(await s.load(png(2048, 2048))));
  s.gl.lost = true;
  await s.draw(2);
  await upload;
  assert.deepEqual([s.log, s.open.size], [['close'], 0]);
  const other = s.pictures.steps((function* () { yield 1; return 'made'; })());
  await s.draw(1);
  assert.equal(await other, undefined);
});

test('other uploads take turns with the pictures and give what they made; one no longer wanted gives nothing', async () => {
  const s = setup(), seen = [];
  const work = function* () { for (let i = 0; i < 3; i++) { seen.push(i); yield FRAME_TEXELS; } return 'made'; };
  const kept = s.pictures.steps(work());
  await s.draw(1);
  assert.deepEqual(seen, [0], 'a full frame\'s worth each');
  await s.draw(3);
  assert.equal(await kept, 'made');
  const dropped = s.pictures.steps(work(), () => false);
  await s.draw(2);
  assert.equal(await dropped, undefined);
});

test('a model\'s textures are its materials\' and the ones its metadata names, each once', () => {
  const [a, b, c] = ['a', 'b', 'c'].map(name => ({name, isTexture: true}));
  const meshes = [{material: [{map: a, colour: 3}, {map: a, other: b}], userData: {}}, {material: {map: null}, userData: {structuralMetadata: {textures: [c, null]}, meshFeatures: {textures: [b]}}}, {userData: {}}];
  assert.deepEqual([...texturesOf({traverse: visit => meshes.forEach(visit)})].map(t => t.name), ['a', 'b', 'c']);
});

const ktx2 = (width, height, levels) => {
  const bytes = new Uint8Array(120), view = new DataView(bytes.buffer);
  bytes.set([0xab, 0x4b, 0x54, 0x58, 0x20, 0x32, 0x30, 0xbb, 0x0d, 0x0a, 0x1a, 0x0a]);
  for (const [at, value] of [[20, width], [24, height], [36, 1], [40, levels]]) view.setUint32(at, value, true);
  return bytes;
};
const levelsOf = (width, height, levels, bytes) => Array.from({length: levels}, (_, k) => { const [w, h] = [Math.max(1, width >> k), Math.max(1, height >> k)]; return {width: w, height: h, data: new Uint8Array(bytes(w, h))}; });

test('a KTX2 picture keeps its block format: its storage has every level, and the levels are copied in strips over the frames', async () => {
  const s = setup({transcode: async () => levelsOf(2048, 4096, 13, (w, h) => Math.ceil(w / 4) * Math.ceil(h / 4) * 16)}), texture = await s.load(ktx2(2048, 4096, 13));
  assert.deepEqual([texture.isCompressedTexture, texture.format, texture.mipmaps.length, texture.mipmaps[1].width, texture.mipmaps[1].data, texture.source.dataReady], [true, 'bc7', 13, 1024, null, false]);
  let done = false;
  const upload = s.pictures.upload(s.model(texture)).then(() => { done = true; });
  await s.draw(1);
  assert.deepEqual(s.log.splice(0), ['transcode 120 to 6', 'allocate', ...[0, 1024, 2048].map(y => `blocks 0: ${y}+1024 2097152 as 8e8c`)], 'three strips of 2 MiB a frame');
  assert.equal(done, false);
  await s.draw(3);
  await upload;
  assert.equal(s.log.length, 1 + 12, 'the last strip and the other levels');
  assert.equal(s.log.at(-1), 'blocks 12: 0+1 16 as 8e8c');
  assert.deepEqual([s.pictures.uploaded, s.pictures.compressed, s.pictures.format, texture.source.dataReady], [1, 1, 'BC7', false]);
});

test('a card without block formats gets plain texels with the file\'s own levels', async () => {
  const s = setup({extensions: [], transcode: async target => { assert.equal(target, 13); return levelsOf(64, 32, 7, (w, h) => w * h * 4); }}), texture = await s.load(ktx2(64, 32, 7));
  assert.deepEqual([texture.format, texture.isCompressedTexture], ['rgba', true]);
  const upload = s.pictures.upload(s.model(texture));
  await s.draw(2);
  await upload;
  assert.deepEqual(s.log.slice(0, 4), ['transcode 120 to 13', 'allocate', 'texels 0: 0+32 8192', 'texels 1: 0+16 2048']);
  assert.equal(s.pictures.format, 'RGBA');
});

test('a KTX2 picture that cannot be read is taken off its material; a tile dropped meanwhile uploads nothing', async t => {
  const warned = t.mock.method(console, 'warn', () => {});
  const refused = setup({transcode: async () => { throw new Error('damaged'); }}), model = refused.model(await refused.load(ktx2(64, 64, 7)));
  await refused.pictures.upload(model);
  assert.deepEqual([model.meshes[0].material.map, warned.mock.callCount()], [null, 1]);
  const missing = setup({missing: 'no WebAssembly', transcode: async () => { throw new Error('no WebAssembly'); }});
  await missing.pictures.upload(missing.model(await missing.load(ktx2(64, 64, 7))));
  assert.equal(warned.mock.callCount(), 1, 'what is missing is said by the transcoder, once');
  let alive = true;
  const dropped = setup({transcode: async () => { alive = false; return levelsOf(64, 64, 7, () => 16); }});
  await dropped.pictures.upload(dropped.model(await dropped.load(ktx2(64, 64, 7))), () => alive);
  await dropped.draw(1);
  assert.deepEqual(dropped.log, ['transcode 120 to 6']);
  await assert.rejects(dropped.load(ktx2(62, 64, 7)), /KTX2/);
});
