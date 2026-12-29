// Headless browser acceptance with an owned map launcher, relay and Chrome profile.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {createHash} from 'node:crypto';
import {mkdir, readFile, rename, rm, stat, unlink, writeFile} from 'node:fs/promises';
import {join} from 'node:path';
import {deflateSync} from 'node:zlib';
import {createInterface} from 'node:readline';
import {setTimeout as delay} from 'node:timers/promises';
import {isDeepStrictEqual} from 'node:util';
import {WaitTimeout, classify, createWorkspace, guardWorkspace, keepTemp, signOf} from './browser-check-infra.mjs';
import {clearExpression, edgeFault, groundExpression, lineExpression, pitExpression} from './coast-seam.mjs';

// Everything this run makes is under one folder, removed on every way out (success, failure, a signal) unless --keep-temp or
// ANAX_DEMO_KEEP_TEMP=1 asks for it to stay (eng/browser-check-infra.mjs).
const workspace = await createWorkspace();
const children = new Set();
const guard = guardWorkspace(workspace, {onSignal: () => stopAll()});
// However the process ends, no Chrome or server is left running (the folder is removed by the guard).
process.on('exit', () => { for (const launched of children) { try { launched.kill('SIGKILL'); } catch { /* already gone */ } } });
const stopAll = async () => { for (const process of [...children].reverse()) await stop(process); };

function child(command, args, observeError) {
  const launched = spawn(command, args, {stdio: ['ignore', 'pipe', observeError ? 'pipe' : 'inherit']});
  if (observeError) {
    launched.stderr.pipe(process.stderr, {end: false});
    createInterface({input: launched.stderr}).on('line', observeError);
  }
  children.add(launched);
  return launched;
}

async function stop(process) {
  if (process.exitCode === null && process.signalCode === null) {
    const exited = once(process, 'exit');
    process.kill('SIGTERM');
    const timeout = setTimeout(() => process.kill('SIGKILL'), 8000);
    try { await exited; } finally { clearTimeout(timeout); }
  }
  children.delete(process);
}

async function ready(process, prefix) {
  let output = '';
  const lines = createInterface({input: process.stdout});
  const timeout = setTimeout(() => lines.close(), 45000);
  try {
    for await (const line of lines) {
      if (line.startsWith(prefix)) return line.slice(prefix.length);
      output += line + '\n';
    }
    throw new Error('Process did not announce its address.\n' + output);
  } finally {
    clearTimeout(timeout);
    lines.close();
    process.stdout.resume();
  }
}

// Deadlines and Chrome's answer time stretch, within bounds, with how slow this machine has proved to be (the speed probe in `check3dBody`).
let timeScale = 1;
const REFERENCE_PROBE_MS = 100, MAX_TIME_SCALE = 3;
// A 3D view counts as loaded only once its shader programs are made too (ADR 0095), which takes a first visit up to half a minute: the wait is long enough for that,
// and one that took long says so.
async function until(check, label, ms = 45000) {
  const nominal = ms, started = Date.now();
  const deadline = Date.now() + Math.round(ms * timeScale);
  do {
    const value = await check();
    if (value) {
      if (Date.now() - started > 12000 * timeScale) console.log(`(${label} took ${((Date.now() - started) / 1000).toFixed(1)} s)`);
      return value;
    }
    await delay(125);
  } while (Date.now() < deadline);
  throw new WaitTimeout(label, nominal);
}

async function channel(url) {
  const socket = new WebSocket(url);
  const pending = new Map(), events = [];
  let sequence = 0, closed = false;
  await new Promise((ok, bad) => {
    socket.addEventListener('open', ok, {once: true});
    socket.addEventListener('error', bad, {once: true});
  });
  socket.addEventListener('message', ({data}) => {
    const message = JSON.parse(data);
    const reply = pending.get(message.id);
    if (!reply) { events.push(message); return; }
    pending.delete(message.id);
    if (message.error) reply.reject(new Error(message.error.message));
    else reply.resolve(message.result);
  });
  // Chrome going away (a crash, or its own exit) fails every call in flight at once instead of leaving each to its timeout.
  socket.addEventListener('close', () => {
    closed = true;
    for (const reply of pending.values()) reply.reject(new Error('Chrome connection closed'));
    pending.clear();
  });
  return {
    events,
    get closed() { return closed; },
    async call(method, params = {}, ms = 30000) {
      if (closed) throw new Error('Chrome connection closed');
      const id = ++sequence;
      let rejectReply;
      const reply = new Promise((resolve, reject) => {
        pending.set(id, {resolve, reject});
        rejectReply = reject;
      });
      socket.send(JSON.stringify({id, method, params}));
      const timeout = setTimeout(() => rejectReply(new Error('Chrome did not answer ' + method)), Math.round(ms * timeScale));
      try { return await reply; } finally { clearTimeout(timeout); pending.delete(id); }
    },
    close: () => socket.close(),
  };
}

// A tiny, valid 3D Tiles tileset in the renderer's shape (ADR 0058): grid-metre frame, identity root transform, per-tile
// translations, content-addressed .glb names. Two flat-coloured ramps stand in for two regions; the page needs no more.
function ramp(color, height, size = 256) {
  const positions = Buffer.alloc(48), indices = Buffer.alloc(12);
  [[0, 0, 0], [size, 0, 0], [size, height, -size], [0, height, -size]].forEach((p, i) => p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)));
  [0, 1, 2, 0, 2, 3].forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: 0}, indices: 1, material: 0}]}],
    materials: [{pbrMetallicRoughness: {baseColorFactor: [...color, 1], metallicFactor: 0, roughnessFactor: 1}, doubleSided: true,
      extensions: {KHR_materials_unlit: {}}}],
    accessors: [{bufferView: 0, componentType: 5126, count: 4, type: 'VEC3', min: [0, 0, -size], max: [size, height, 0]},
      {bufferView: 1, componentType: 5123, count: 6, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: 0, byteLength: 48, target: 34962}, {buffer: 0, byteOffset: 48, byteLength: 12, target: 34963}],
    buffers: [{byteLength: 60}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat([positions, indices]);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

// A structure content in the renderer's shape (ADR 0060): an unlit mesh coloured per vertex (COLOR_0), here one closed box
// 56 m square and 60 m tall in the middle of the region, so it stands out of either ramp.
function block(color, top = 60) {
  const corners = [];
  for (const up of [0, top]) for (const [east, north] of [[100, 100], [156, 100], [156, 156], [100, 156]]) corners.push([east, up, -north]);
  // Counter-clockwise seen from outside in the y-up frame: bottom, top, then the four walls.
  const faces = [[0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]];
  const positions = Buffer.alloc(corners.length * 12), colors = Buffer.alloc(corners.length * 4), indices = Buffer.alloc(faces.length * 6);
  corners.forEach((p, i) => { p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)); [...color, 1].forEach((v, j) => colors.writeUInt8(Math.round(v * 255), i * 4 + j)); });
  faces.flat().forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: 0, COLOR_0: 1}, indices: 2, material: 0}]}],
    materials: [{pbrMetallicRoughness: {baseColorFactor: [1, 1, 1, 1], metallicFactor: 0, roughnessFactor: 1}, doubleSided: true,
      extensions: {KHR_materials_unlit: {}}}],
    accessors: [{bufferView: 0, componentType: 5126, count: 8, type: 'VEC3', min: [100, 0, -156], max: [156, top, -100]},
      {bufferView: 1, componentType: 5121, normalized: true, count: 8, type: 'VEC4'},
      {bufferView: 2, componentType: 5123, count: faces.length * 3, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: 0, byteLength: 96, target: 34962}, {buffer: 0, byteOffset: 96, byteLength: 32, target: 34962},
      {buffer: 0, byteOffset: 128, byteLength: indices.length, target: 34963}],
    buffers: [{byteLength: 128 + indices.length}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat([positions, colors, indices]);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

// A structure content of one box, {east: [e0, e1], north: [n0, n1], z: [z0, z1], color, open}, unlit and coloured per vertex as
// block() is. An `open` box has no bottom face: the renderer cuts away what lies under the terrain, so a box standing in the bed keeps none there.
function box({east, north, z, color, open = false}) {
  const corners = [];
  for (const up of z) for (const [e, n] of [[east[0], north[0]], [east[1], north[0]], [east[1], north[1]], [east[0], north[1]]]) corners.push([e, up, -n]);
  const faces = [...(open ? [] : [[0, 2, 1], [0, 3, 2]]), [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]];
  const positions = Buffer.alloc(96), colors = Buffer.alloc(32), indices = Buffer.alloc(faces.length * 6);
  corners.forEach((p, i) => { p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)); [...color, 1].forEach((v, j) => colors.writeUInt8(Math.round(v * 255), i * 4 + j)); });
  faces.flat().forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: 0, COLOR_0: 1}, indices: 2, material: 0}]}],
    materials: [{pbrMetallicRoughness: {baseColorFactor: [1, 1, 1, 1], metallicFactor: 0, roughnessFactor: 1}, doubleSided: true,
      extensions: {KHR_materials_unlit: {}}}],
    accessors: [{bufferView: 0, componentType: 5126, count: 8, type: 'VEC3', min: [east[0], z[0], -north[1]], max: [east[1], z[1], -north[0]]},
      {bufferView: 1, componentType: 5121, normalized: true, count: 8, type: 'VEC4'},
      {bufferView: 2, componentType: 5123, count: faces.length * 3, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: 0, byteLength: 96, target: 34962}, {buffer: 0, byteOffset: 96, byteLength: 32, target: 34962},
      {buffer: 0, byteOffset: 128, byteLength: indices.length, target: 34963}],
    buffers: [{byteLength: 128 + indices.length}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat([positions, colors, indices]);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

// A box as box() above, each face its own colour ({top, south, east, north, west}, as the renderer bakes each face's own light into
// its texture, ADR 0063), its walls leaning out by `lean` metres from top to bottom (the sunken cube's do by a hair, so straight down the top camera
// sees a sliver of each wall along the top's edge).
function facedBox({east, north, z, colors, lean = 0, open = false}) {
  const corners = [];
  for (const up of z) {
    const out = up === z[0] ? lean : 0;
    for (const [e, n] of [[east[0] - out, north[0] - out], [east[1] + out, north[0] - out], [east[1] + out, north[1] + out], [east[0] - out, north[1] + out]]) corners.push([e, up, -n]);
  }
  const quads = [...(open ? [] : [[[0, 3, 2, 1], colors.bottom ?? colors.top]]), [[4, 5, 6, 7], colors.top], [[0, 1, 5, 4], colors.south], [[1, 2, 6, 5], colors.east],
    [[2, 3, 7, 6], colors.north], [[3, 0, 4, 7], colors.west]];
  const points = [], tints = [], faces = [];
  for (const [quad, color] of quads) {
    const first = points.length;
    for (const k of quad) { points.push(corners[k]); tints.push(color); }
    faces.push([first, first + 1, first + 2], [first, first + 2, first + 3]);
  }
  const positions = Buffer.alloc(points.length * 12), colours = Buffer.alloc(points.length * 4), indices = Buffer.alloc(faces.length * 6);
  points.forEach((p, i) => { p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)); [...tints[i], 1].forEach((v, j) => colours.writeUInt8(Math.round(v * 255), i * 4 + j)); });
  faces.flat().forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const min = [0, 1, 2].map(j => Math.min(...points.map(p => p[j]))), max = [0, 1, 2].map(j => Math.max(...points.map(p => p[j])));
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: 0, COLOR_0: 1}, indices: 2, material: 0}]}],
    materials: [{pbrMetallicRoughness: {baseColorFactor: [1, 1, 1, 1], metallicFactor: 0, roughnessFactor: 1}, doubleSided: true,
      extensions: {KHR_materials_unlit: {}}}],
    accessors: [{bufferView: 0, componentType: 5126, count: points.length, type: 'VEC3', min, max},
      {bufferView: 1, componentType: 5121, normalized: true, count: points.length, type: 'VEC4'},
      {bufferView: 2, componentType: 5123, count: faces.length * 3, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: 0, byteLength: positions.length, target: 34962},
      {buffer: 0, byteOffset: positions.length, byteLength: colours.length, target: 34962},
      {buffer: 0, byteOffset: positions.length + colours.length, byteLength: indices.length, target: 34963}],
    buffers: [{byteLength: positions.length + colours.length + indices.length + (4 - indices.length % 4) % 4}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat([positions, colours, indices, Buffer.alloc((4 - indices.length % 4) % 4)]);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

// ADR 0076 amended 2026-12-22: a structure content of many boxes in one mesh, as a region's builds are one. Each {east, north, z, color} is closed;
// `only` keeps the faces it names (of bottom, top, south, east, north, west: an open piece) and `inward` turns every face about (an inside-out one).
function pieces(list) {
  const FACES = {bottom: [0, 3, 2, 1], top: [4, 5, 6, 7], south: [0, 1, 5, 4], east: [1, 2, 6, 5], north: [2, 3, 7, 6], west: [3, 0, 4, 7]};
  const points = [], tints = [], faces = [];
  for (const {east, north, z, color, only = Object.keys(FACES), inward = false} of list) {
    const first = points.length;
    for (const up of z) for (const [e, n] of [[east[0], north[0]], [east[1], north[0]], [east[1], north[1]], [east[0], north[1]]]) { points.push([e, up, -n]); tints.push(color); }
    for (const name of only) {
      const quad = FACES[name].map(k => first + k), [a, b, c, d] = inward ? quad.reverse() : quad;
      faces.push([a, b, c], [a, c, d]);
    }
  }
  const positions = Buffer.alloc(points.length * 12), colours = Buffer.alloc(points.length * 4), indices = Buffer.alloc(faces.length * 6);
  points.forEach((p, i) => { p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)); [...tints[i], 1].forEach((v, j) => colours.writeUInt8(Math.round(v * 255), i * 4 + j)); });
  faces.flat().forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const min = [0, 1, 2].map(j => Math.min(...points.map(p => p[j]))), max = [0, 1, 2].map(j => Math.max(...points.map(p => p[j])));
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: 0, COLOR_0: 1}, indices: 2, material: 0}]}],
    materials: [{pbrMetallicRoughness: {baseColorFactor: [1, 1, 1, 1], metallicFactor: 0, roughnessFactor: 1}, doubleSided: true,
      extensions: {KHR_materials_unlit: {}}}],
    accessors: [{bufferView: 0, componentType: 5126, count: points.length, type: 'VEC3', min, max},
      {bufferView: 1, componentType: 5121, normalized: true, count: points.length, type: 'VEC4'},
      {bufferView: 2, componentType: 5123, count: faces.length * 3, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: 0, byteLength: positions.length, target: 34962},
      {buffer: 0, byteOffset: positions.length, byteLength: colours.length, target: 34962},
      {buffer: 0, byteOffset: positions.length + colours.length, byteLength: indices.length, target: 34963}],
    buffers: [{byteLength: positions.length + colours.length + indices.length}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat([positions, colours, indices]);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

// A minimal PNG (8-bit RGBA, no filter) for the water fixtures, written here so the test needs no image library.
const CRC_TABLE = Array.from({length: 256}, (_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xEDB88320 ^ (c >>> 1) : c >>> 1; return c >>> 0; });
function png(width, height, rgba) {
  const crc = data => { let c = 0xFFFFFFFF; for (const b of data) c = CRC_TABLE[(c ^ b) & 255] ^ (c >>> 8); return (c ^ 0xFFFFFFFF) >>> 0; };
  const chunk = (type, data) => {
    const head = Buffer.alloc(8); head.writeUInt32BE(data.length, 0); head.write(type, 4, 'latin1');
    const tail = Buffer.alloc(4); tail.writeUInt32BE(crc(Buffer.concat([head.subarray(4), data])), 0);
    return Buffer.concat([head, data, tail]);
  };
  const header = Buffer.alloc(13); header.writeUInt32BE(width, 0); header.writeUInt32BE(height, 4); header.set([8, 6, 0, 0, 0], 8);
  const rows = Buffer.alloc(height * (width * 4 + 1));
  for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) rows.set(rgba(x, y), y * (width * 4 + 1) + 1 + x * 4);
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', header), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))]);
}

// An 8-bit grey PNG (colour type 0), the shape of a structure content's sun page (ADR 0087), one value `value(x, y)` per texel.
function grayPng(width, height, value) {
  const crc = data => { let c = 0xFFFFFFFF; for (const b of data) c = CRC_TABLE[(c ^ b) & 255] ^ (c >>> 8); return (c ^ 0xFFFFFFFF) >>> 0; };
  const chunk = (type, data) => {
    const head = Buffer.alloc(8); head.writeUInt32BE(data.length, 0); head.write(type, 4, 'latin1');
    const tail = Buffer.alloc(4); tail.writeUInt32BE(crc(Buffer.concat([head.subarray(4), data])), 0);
    return Buffer.concat([head, data, tail]);
  };
  const header = Buffer.alloc(13); header.writeUInt32BE(width, 0); header.writeUInt32BE(height, 4); header.set([8, 0, 0, 0, 0], 8);
  const rows = Buffer.alloc(height * (width + 1));
  for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) rows[y * (width + 1) + 1 + x] = value(x, y);
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', header), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))]);
}

// ADR 0087: a textured structure content of one open box in the shape the renderer bakes (ADR 0063): float POSITION and TEXCOORD_0, one
// unlit material with a 4 x 4 page of one grey, and, with `sun` (0 to 255), the page's sun share as an EXT_structural_metadata property texture
// (class `structure`, property `sun`, channel 0 of a 4 x 4 grey PNG) named by the primitive, as Glb.WriteTexturedStructure writes it. The box's every texel
// has the same colour and share, so the share is the box's own: what changes with the caustic tier is the gain alone. With `page` (its height, 128 or 64) the
// pictures are 128 texels wide with a pattern in their first 32 rows, which the box shows, and the stored coordinates are normalized shorts: ADR 0094's page
// whose charts end in its upper half, whole or stored as that half (the same texels, the coordinate down the page twice as large).
function sunBox({east, north, z, grey = 150, sun = null, page = null}) {
  const corners = [];
  for (const up of z) for (const [e, n] of [[east[0], north[0]], [east[1], north[0]], [east[1], north[1]], [east[0], north[1]]]) corners.push([e, up, -n]);
  const faces = [[4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]];
  const positions = Buffer.alloc(96), uvs = Buffer.alloc(64), indices = Buffer.alloc(faces.length * 6);
  corners.forEach((p, i) => { p.forEach((v, j) => positions.writeFloatLE(v, i * 12 + j * 4)); 
    if (page) { uvs.writeUInt16LE([2311, 60123, 57005, 4099][i % 4], i * 4); uvs.writeUInt16LE([2203, 3511, 13007, 14111, 12001, 2777, 4001, 9001][i] * 128 / page, i * 4 + 2); }
    else { uvs.writeFloatLE(0.5, i * 8); uvs.writeFloatLE(0.5, i * 8 + 4); } });
  faces.flat().forEach((v, i) => indices.writeUInt16LE(v, i * 2));
  const pad = data => Buffer.concat([data, Buffer.alloc((4 - data.length % 4) % 4)]);
  const noise = (x, y, k) => (y < 32 ? (x * 7919 + y * 104729 + k * 1299709) >>> 3 & 255 : k < 3 ? 90 : 0);
  const pictures = page ? [png(128, page, (x, y) => [noise(x, y, 0), noise(x, y, 1), noise(x, y, 2), 255]), grayPng(128, page, (x, y) => noise(x, y, 3))]
    : [png(4, 4, () => [grey, grey, grey, 255]), grayPng(4, 4, () => sun)];
  const raw = [positions, page ? uvs.subarray(0, 32) : uvs, indices, ...pictures.slice(0, sun !== null ? 2 : 1)];
  const parts = raw.map(pad), lengths = raw.map(r => r.length), offsets = []; let at = 0;
  for (const p of parts) { offsets.push(at); at += p.length; }
  const primitive = {attributes: {POSITION: 0, TEXCOORD_0: 1}, indices: 2, material: 0, mode: 4};
  const document = {
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit', ...(sun !== null ? ['EXT_structural_metadata'] : [])],
    ...(sun !== null ? {extensions: {EXT_structural_metadata: {
      schema: {id: 'anaximander_structure', classes: {structure: {properties: {sun: {type: 'SCALAR', componentType: 'UINT8', normalized: true}}}}},
      propertyTextures: [{class: 'structure', properties: {sun: {index: 1, texCoord: 0, channels: [0]}}}]}}} : {}),
    scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [sun !== null ? {...primitive, extensions: {EXT_structural_metadata: {propertyTextures: [0]}}} : primitive]}],
    materials: [{pbrMetallicRoughness: {baseColorTexture: {index: 0}, metallicFactor: 0, roughnessFactor: 1}, doubleSided: true, extensions: {KHR_materials_unlit: {}}}],
    textures: [{sampler: 0, source: 0}, ...(sun !== null ? [{sampler: 1, source: 1}] : [])],
    samplers: [{magFilter: 9729, minFilter: 9987, wrapS: 33071, wrapT: 33071}, ...(sun !== null ? [{magFilter: 9729, minFilter: 9729, wrapS: 33071, wrapT: 33071}] : [])],
    images: [{bufferView: 3, mimeType: 'image/png'}, ...(sun !== null ? [{bufferView: 4, mimeType: 'image/png'}] : [])],
    accessors: [{bufferView: 0, componentType: 5126, count: 8, type: 'VEC3', min: [east[0], z[0], -north[1]], max: [east[1], z[1], -north[0]]},
      {bufferView: 1, count: 8, type: 'VEC2', ...(page ? {componentType: 5123, normalized: true} : {componentType: 5126})}, {bufferView: 2, componentType: 5123, count: faces.length * 3, type: 'SCALAR'}],
    bufferViews: [{buffer: 0, byteOffset: offsets[0], byteLength: lengths[0], target: 34962}, {buffer: 0, byteOffset: offsets[1], byteLength: lengths[1], target: 34962},
      {buffer: 0, byteOffset: offsets[2], byteLength: lengths[2], target: 34963}, ...lengths.slice(3).map((byteLength, k) => ({buffer: 0, byteOffset: offsets[3 + k], byteLength}))],
    buffers: [{byteLength: at}],
  };
  const json = Buffer.from(JSON.stringify(document));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat(parts);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const chunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, chunk('JSON', padded), chunk('BIN\0', bin)]);
}

// A region tile with a skirt in the renderer's shape (ADR 0075): a flat top at `height` showing a solid-colour picture and, under its south edge,
// the skirt primitive: its own vertices with POSITION, TEXCOORD_0 (the edge's drape coordinate at the top and the bottom) and `_ANAXSKIRT` (the depth
// below the top, metres: 0 at the top, `height` at the bottom, which hangs to 0), unlit and single-sided, textured with the same picture.
// The picture is a 16 x 16 checker of 4-texel blocks whose mean is `color`: mip levels 0 to 2 show the checker and levels 3 and 4 the mean, so
// only a read from the coarse mip gives the reference's colour.
function skirtTile({color, height, checker = [0, 0, 0]}) {
  const parts = [], views = [], accessors = [];
  let offset = 0;
  const add = (data, target) => { const padded = Buffer.concat([data, Buffer.alloc((4 - data.length % 4) % 4)]); views.push({buffer: 0, byteOffset: offset, byteLength: data.length, ...(target ? {target} : {})}); parts.push(padded); offset += padded.length; return views.length - 1; };
  const accessor = (view, count, type, componentType, extra = {}) => { accessors.push({bufferView: view, componentType, count, type, ...extra}); return accessors.length - 1; };
  const floats = values => { const b = Buffer.alloc(values.length * 4); values.forEach((v, i) => b.writeFloatLE(v, i * 4)); return b; };
  const shorts = values => { const b = Buffer.alloc(values.length * 2); values.forEach((v, i) => b.writeUInt16LE(v, i * 2)); return b; };
  // y up: (east, up, -north). The skirt's vertices: top west, bottom west, top east, bottom east, along north 0, outward (south) facing.
  const top = [[0, height, 0], [256, height, 0], [256, height, -256], [0, height, -256]];
  const terrain = [accessor(add(floats(top.flat()), 34962), 4, 'VEC3', 5126, {min: [0, height, -256], max: [256, height, 0]}),
    accessor(add(floats([0, 1, 1, 1, 1, 0, 0, 0]), 34962), 4, 'VEC2', 5126), accessor(add(shorts([0, 1, 2, 0, 2, 3]), 34963), 6, 'SCALAR', 5123)];
  const wall = [[0, height, 0], [0, 0, 0], [256, height, 0], [256, 0, 0]];
  const skirt = [accessor(add(floats(wall.flat()), 34962), 4, 'VEC3', 5126, {min: [0, 0, 0], max: [256, height, 0]}),
    accessor(add(floats([0, 1, 0, 1, 1, 1, 1, 1]), 34962), 4, 'VEC2', 5126), accessor(add(floats([0, height, 0, height]), 34962), 4, 'SCALAR', 5126),
    accessor(add(shorts([2, 0, 1, 2, 1, 3]), 34963), 6, 'SCALAR', 5123)];
  const image = add(png(16, 16, (x, y) => [...color.map((c, k) => Math.round(c * 255) + (((x >> 2) + (y >> 2)) % 2 ? -checker[k] : checker[k])), 255]));
  const material = {pbrMetallicRoughness: {baseColorTexture: {index: 0}, metallicFactor: 0, roughnessFactor: 1}, doubleSided: false, extensions: {KHR_materials_unlit: {}}};
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit'], scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: terrain[0], TEXCOORD_0: terrain[1]}, indices: terrain[2], material: 0},
      {attributes: {POSITION: skirt[0], TEXCOORD_0: skirt[1], _ANAXSKIRT: skirt[2]}, indices: skirt[3], material: 1}]}],
    materials: [material, material], textures: [{sampler: 0, source: 0}],
    samplers: [{magFilter: 9729, minFilter: 9987, wrapS: 33071, wrapT: 33071}], images: [{bufferView: image, mimeType: 'image/png'}],
    accessors, bufferViews: views, buffers: [{byteLength: offset}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat(parts);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const glbChunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, glbChunk('JSON', padded), glbChunk('BIN\0', bin)]);
}

// A region tile with view-dependent water in the renderer's shape (ADR 0068, trimmed by ADR 0078): a flat bed at `bedHeight` showing the
// bed picture, and the water primitive at `waterHeight` with its own vertices, the marker attribute, a flat base colour (`baked`, display bytes; the file
// holds it linear, blended, alpha 1) and the EXT_structural_metadata property texture (depth and sun share in a PNG). With `pane` the west edge
// has a side pane from the bed to the water: its own primitive with the `_ANAXPANE` marker, no texture coordinates and a flat opaque colour.
// `bed` is a colour, or a function of the 64 x 64 bed picture's texel (a pattern, so where the water's ray reads the bed shows).
// `sun` is the bed's sun share (property blue), a byte or a function of the 4 x 4 property texel's column (x 0 at the west edge). `depthRange` is
// the range the tile states for its depth codes, metres (ADR 0076 amended 2026-12-21); without one a code of 255 is a bed of unknown depth. `lit` is a byte or a
// function of the column too. The properties are written as the renderer writes them since ADR 0094: the depth in a grey picture, the shares that vary in a
// second one (grey for one, red and green for two), and a share that is 0 or 255 everywhere as its class property's `default`; with `packed`, all three in one
// RGBA picture, as it wrote them before.
// `bedHeight` may be a function of (east, north), linear over the tile (its corners are what is stored); `sides` are the edges with a pane ('W' by default) and
// `paneFrom` the height a pane stands on where that is not the bed (the ocean's, ADR 0098). `across` is the depth picture's width in texels (not `packed`).
function waterTile({bed, baked, bedHeight, waterHeight, depthCode, lit, sun = 0, pane = null, sides = 'W', paneFrom = null, depthRange = null, packed = false, across = 4}) {
  const ground = typeof bedHeight === 'function' ? bedHeight : () => bedHeight;
  const shares = Object.entries({lit, sun}).map(([name, share]) => [name, typeof share === 'function' ? share : () => share]);
  const everywhere = Object.fromEntries(packed ? [] : shares.map(([name, share]) => [name, share(0)]).filter(([, value], i) => (value === 0 || value === 255) && [1, 2, 3].every(x => shares[i][1](x) === value)));
  const varying = shares.filter(([name]) => !(name in everywhere));
  const stored = name => ({index: varying.length && name !== 'depth' && !packed ? 2 : 1, texCoord: 0, channels: [name === 'depth' ? 0 : varying.findIndex(([own]) => own === name) + (packed ? 1 : 0)]});
  const images = [typeof bed === 'function' ? png(64, 64, bed) : png(4, 4, () => [...bed, 255]),
    ...(packed ? [png(4, 4, x => [typeof depthCode === 'function' ? depthCode(x) : depthCode, ...shares.map(([, share]) => share(x)), 255])]
      : [grayPng(across, 4, x => (typeof depthCode === 'function' ? depthCode(x) : depthCode)), ...(varying.length === 1 ? [grayPng(4, 4, varying[0][1])]
        : varying.length === 2 ? [png(4, 4, x => [varying[0][1](x), varying[1][1](x), 0, 255])] : [])])];
  const linear = bytes => [...bytes.map(c => { const v = c / 255; return v <= 0.04045 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }), 1];
  const parts = [];
  let offset = 0;
  const views = [];
  const add = (data, target) => { const padded = Buffer.concat([data, Buffer.alloc((4 - data.length % 4) % 4)]); views.push({buffer: 0, byteOffset: offset, byteLength: data.length, ...(target ? {target} : {})}); parts.push(padded); offset += padded.length; return views.length - 1; };
  const quad = up => { const b = Buffer.alloc(48); [[0, 0], [256, 0], [256, 256], [0, 256]].forEach(([e, n], i) => [e, up(e, n), -n].forEach((v, j) => b.writeFloatLE(v, i * 12 + j * 4))); return b; };
  const uv = () => { const b = Buffer.alloc(32); [[0, 1], [1, 1], [1, 0], [0, 0]].flat().forEach((v, i) => b.writeFloatLE(v, i * 4)); return b; };
  const indices = () => { const b = Buffer.alloc(12); [0, 1, 2, 0, 2, 3].forEach((v, i) => b.writeUInt16LE(v, i * 2)); return b; };
  const marker = () => { const b = Buffer.alloc(16); for (let i = 0; i < 4; i++) b.writeFloatLE(1, i * 4); return b; };
  const accessors = [];
  const accessor = (view, count, type, componentType, extra = {}) => { accessors.push({bufferView: view, componentType, count, type, ...extra}); return accessors.length - 1; };
  const bounds = up => { const heights = [up(0, 0), up(256, 0), up(256, 256), up(0, 256)]; return {min: [0, Math.min(...heights), -256], max: [256, Math.max(...heights), 0]}; };
  const surface = () => waterHeight;
  const tp = accessor(add(quad(ground), 34962), 4, 'VEC3', 5126, bounds(ground)), tt = accessor(add(uv(), 34962), 4, 'VEC2', 5126), ti = accessor(add(indices(), 34963), 6, 'SCALAR', 5123);
  const wp = accessor(add(quad(surface), 34962), 4, 'VEC3', 5126, bounds(surface)), wt = accessor(add(uv(), 34962), 4, 'VEC2', 5126);
  const wm = accessor(add(marker(), 34962), 4, 'SCALAR', 5126), wi = accessor(add(indices(), 34963), 6, 'SCALAR', 5123);
  // The panes, along the tile's sides from the bed (or `paneFrom`) up to the water (y up: east, up, -north).
  const ends = {W: [[0, 0], [0, 256]], E: [[256, 0], [256, 256]], S: [[0, 0], [256, 0]], N: [[0, 256], [256, 256]]};
  const paneCorners = [...sides].flatMap(side => { const [a, b] = ends[side], low = ([e, n]) => paneFrom ?? ground(e, n); return [[a, low(a)], [b, low(b)], [b, waterHeight], [a, waterHeight]]; })
    .map(([[e, n], up]) => [e, up, -n]);
  const paneBuffer = () => { const b = Buffer.alloc(paneCorners.length * 12); paneCorners.flat().forEach((v, i) => b.writeFloatLE(v, i * 4)); return b; };
  const paneIndices = () => { const b = Buffer.alloc(sides.length * 12); [...sides].forEach((_, side) => [0, 1, 2, 0, 2, 3].forEach((v, i) => b.writeUInt16LE(side * 4 + v, side * 12 + i * 2))); return b; };
  const paneMarker = () => { const b = Buffer.alloc(paneCorners.length * 4); paneCorners.forEach((_, i) => b.writeFloatLE(1, i * 4)); return b; };
  const pp = pane && accessor(add(paneBuffer(), 34962), paneCorners.length, 'VEC3', 5126,
    {min: [0, 1, 2].map(k => Math.min(...paneCorners.map(c => c[k]))), max: [0, 1, 2].map(k => Math.max(...paneCorners.map(c => c[k])))});
  const pm = pane && accessor(add(paneMarker(), 34962), paneCorners.length, 'SCALAR', 5126);
  const pi = pane && accessor(add(paneIndices(), 34963), sides.length * 6, 'SCALAR', 5123);
  const imageViews = images.map(image => add(image));
  const material = (texture, blend) => ({pbrMetallicRoughness: {baseColorTexture: {index: texture}, metallicFactor: 0, roughnessFactor: 1},
    ...(blend ? {alphaMode: 'BLEND'} : {}), doubleSided: true, extensions: {KHR_materials_unlit: {}}});
  const flat = (colour, blend) => ({pbrMetallicRoughness: {baseColorFactor: linear(colour), metallicFactor: 0, roughnessFactor: 1},
    ...(blend ? {alphaMode: 'BLEND'} : {}), doubleSided: true, extensions: {KHR_materials_unlit: {}}});
  const property = name => ({type: 'SCALAR', componentType: 'UINT8', normalized: true, ...(name in everywhere ? {default: everywhere[name] / 255} : {})});
  const json = Buffer.from(JSON.stringify({
    asset: {version: '2.0'}, extensionsUsed: ['KHR_materials_unlit', 'EXT_structural_metadata'],
    extensions: {EXT_structural_metadata: {schema: {id: 'anaximander_water', classes: {water: {properties: {depth: property('depth'), lit: property('lit'), sun: property('sun')}}}},
      propertyTextures: [{class: 'water', properties: Object.fromEntries(['depth', ...varying.map(([name]) => name)].map(name => [name, stored(name)]))}]}},
    scene: 0, scenes: [{nodes: [0]}], nodes: [{mesh: 0}],
    meshes: [{primitives: [{attributes: {POSITION: tp, TEXCOORD_0: tt}, indices: ti, material: 0},
      {attributes: {POSITION: wp, TEXCOORD_0: wt, _ANAXWATER: wm}, indices: wi, material: 1, extensions: {EXT_structural_metadata: {propertyTextures: [0]}},
        ...(depthRange ? {extras: {anaximander: {depthRange}}} : {})},
      ...(pane ? [{attributes: {POSITION: pp, _ANAXPANE: pm}, indices: pi, material: 2}] : [])]}],
    materials: [material(0, false), flat(baked, true), flat(pane ?? [0, 0, 0], false)],
    textures: images.map((_, source) => ({sampler: 0, source})),
    samplers: [{magFilter: 9729, minFilter: 9729, wrapS: 33071, wrapT: 33071}],
    images: imageViews.map(bufferView => ({bufferView, mimeType: 'image/png'})),
    accessors, bufferViews: views, buffers: [{byteLength: offset}],
  }));
  const padded = Buffer.concat([json, Buffer.alloc((4 - json.length % 4) % 4, 0x20)]);
  const bin = Buffer.concat(parts);
  const header = Buffer.alloc(12);
  header.write('glTF', 0, 'latin1');
  header.writeUInt32LE(2, 4);
  header.writeUInt32LE(12 + 8 + padded.length + 8 + bin.length, 8);
  const glbChunk = (type, data) => { const h = Buffer.alloc(8); h.writeUInt32LE(data.length, 0); h.write(type, 4, 'latin1'); return Buffer.concat([h, data]); };
  return Buffer.concat([header, glbChunk('JSON', padded), glbChunk('BIN\0', bin)]);
}

async function writeTileset(folder, regions) {
  await mkdir(folder, {recursive: true});
  const tiles = [];
  for (const {x, y, color, height, structure, skirt} of regions) {
    const bytes = skirt ? skirtTile({color, height, ...(typeof skirt === 'object' ? skirt : {})}) : ramp(color, height);
    const name = `1-${x}-${y}-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
    await writeFile(join(folder, name), bytes);
    const top = structure ? 60 : height;
    const half = top / 2 || 0.5;
    // Terrain first, then the structures, as separate contents of one node (3D Tiles 1.1 `contents`, ADR 0060).
    const contents = [{uri: name}];
    if (structure) {
      const shell = block(structure);
      const shellName = `1-${x}-${y}-structure-${createHash('sha256').update(shell).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, shellName), shell);
      contents.push({uri: shellName});
    }
    tiles.push({names: contents.map(content => content.uri), transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x * 256, y * 256, 0, 1], geometricError: 0,
      boundingVolume: {box: [128, 128, half, 128, 0, 0, 0, 128, 0, 0, 0, half]}, ...(contents.length > 1 ? {contents} : {content: contents[0]})});
  }
  const west = Math.min(...regions.map(r => r.x)) * 256, east = (Math.max(...regions.map(r => r.x)) + 1) * 256;
  const south = Math.min(...regions.map(r => r.y)) * 256, north = (Math.max(...regions.map(r => r.y)) + 1) * 256;
  const index = {asset: {version: '1.1'}, geometricError: 1024, root: {
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1], geometricError: 512, refine: 'REPLACE',
    boundingVolume: {box: [(west + east) / 2, (south + north) / 2, 30, (east - west) / 2, 0, 0, 0, (north - south) / 2, 0, 0, 0, 30]},
    children: tiles.map(({names, ...tile}) => tile)}};
  // Atomically, as the renderer does: a viewer sees the old index or the new one.
  await writeFile(join(folder, 'tileset.json.tmp'), JSON.stringify(index));
  await rename(join(folder, 'tileset.json.tmp'), join(folder, 'tileset.json'));
  return tiles.map(tile => tile.names);
}

// A two-level tileset: a coarse parent (zoom 2, 512 m square, geometricError 256) over two region tiles (zoom 1, error 0), the shape of
// the renderer's quadtree (ADR 0058). A view of the pair needs the leaves, and the parent is what shows until they arrive. `at` lists the region
// columns such a parent stands at (one by default); the names returned are the first one's.
async function writeParentTileset(folder, {parent, leaves, at = [1000]}) {
  await mkdir(folder, {recursive: true});
  const save = async (bytes, zoom, x, y) => {
    const name = `${zoom}-${x}-${y}-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
    await writeFile(join(folder, name), bytes);
    return name;
  };
  const translation = (x, y) => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, 0, 1];
  const parents = [];
  for (const x of at) {
    const name = await save(ramp(parent, 10, 512), 2, x, 1000), leafNames = [], children = [];
    for (const [index, color] of leaves.entries()) {
      const leaf = await save(ramp(color, 20), 1, x + index, 1000);
      leafNames.push(leaf);
      children.push({transform: translation(index * 256, 0), geometricError: 0, content: {uri: leaf},
        boundingVolume: {box: [128, 128, 10, 128, 0, 0, 0, 128, 0, 0, 0, 10]}});
    }
    parents.push({name, leafNames, tile: {transform: translation(x * 256, 1000 * 256), geometricError: 256, content: {uri: name},
      boundingVolume: {box: [256, 128, 10, 256, 0, 0, 0, 128, 0, 0, 0, 10]}, children}});
  }
  const west = at[0] * 256, east = at.at(-1) * 256 + 512;
  const index = {asset: {version: '1.1'}, geometricError: 1024, root: {
    transform: translation(0, 0), geometricError: 512, refine: 'REPLACE',
    boundingVolume: {box: [(west + east) / 2, 1000 * 256 + 128, 10, (east - west) / 2, 0, 0, 0, 128, 0, 0, 0, 10]},
    children: parents.map(({tile}) => tile)}};
  await writeFile(join(folder, 'tileset.json.tmp'), JSON.stringify(index));
  await rename(join(folder, 'tileset.json.tmp'), join(folder, 'tileset.json'));
  return {parentName: parents[0].name, leafNames: parents[0].leafNames};
}

// One try at the whole 3D check, in its own folder `dir` and with its own server and Chrome (all stopped when it ends, either way). `context`
// is how the caller sees what the browser reported if it fails: Chrome's lost-GPU lines (`distress`), the page, and where its page began.
async function check3dAttempt(dir, context) {
  const owned = [];
  const own = (command, args, observeError) => { const launched = child(command, args, observeError); owned.push(launched); return launched; };
  try {
    await check3dBody(dir, context, own);
  } finally {
    for (const launched of owned.reverse()) await stop(launched);
  }
}

async function check3dBody(dir, context, child) {
  // The engine is fetched, not committed (ADR 0073): say what to run rather than fail on 404s.
  try { await stat('eng/map-demo/vendor/basis/basisu_transcoder_module_st.wasm'); } catch {
    throw new Error('The texture transcoder is not in eng/map-demo/vendor. Run python3 eng/vendor-basis.py (mise run test:demo:browser does it first).');
  }
  try { await stat('eng/map-demo/vendor/three/build/three.module.js'); await stat('eng/map-demo/vendor/3d-tiles-renderer/build/index.three.js'); } catch {
    throw new Error('three.js and 3DTilesRendererJS are not in eng/map-demo/vendor. Run python3 eng/vendor-three.py (mise run test:demo:browser does it first).');
  }
  const root = join(dir, 'maps3d');
  await mkdir(root, {recursive: true});
  const server = child('python3', ['-c', `
import sys
from pathlib import Path
sys.path.insert(0, 'eng')
import json
from demo import MapSource, listen, sample_tile
root = Path(sys.argv[1])
for x in (1000, 1001):
    (root / f'map-1-{x}-1000-objects.png').write_bytes(sample_tile(1, x, 1000))
# Region details as the database would give them: the checks rewrite meta.json to change a region's name or state.
class Details:
    def read(self):
        try:
            return json.loads((root / 'meta.json').read_text())
        except (OSError, ValueError):
            return {'regions': [], 'warning': None}
with listen(MapSource(root, metadata=Details()), 0, None) as server:
    print(f'Map demo: http://127.0.0.1:{server.server_port}', flush=True)
    server.serve_forever()
`, root]);
  const base = await ready(server, 'Map demo: ');
  const green = [0.2, 0.8, 0.3], orange = [0.95, 0.45, 0.05], blue = [0.1, 0.25, 0.95], magenta = [0.9, 0.1, 0.9], yellow = [0.95, 0.9, 0.1];
  const folder = join(root, '3d');
  // Region (1001, 1000) has two contents: its terrain and a structure block (ADR 0060).
  const names = await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20},
    {x: 1001, y: 1000, color: orange, height: 40, structure: magenta}]);
  // A separate Chrome with software WebGL: the 2D checks run with the GPU off.
  const profile = join(dir, 'chrome3d');
  const gl = child(process.env.ANAX_DEMO_CHROME || 'google-chrome', ['--headless', '--no-first-run', '--disable-background-networking',
    '--disable-component-update', '--disable-default-apps', '--enable-unsafe-swiftshader', '--use-angle=swiftshader',
    // On a busy machine one software-rendered frame can outlast Chrome's GPU watchdog, which then kills the GPU process ("GPU state invalid after
    // WaitForGetOffsetInRange"); this run is not a user session, so the watchdog and the timer and renderer throttling of a hidden window are off.
    '--disable-gpu-watchdog', '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows',
    '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'],
  // Chrome's own account of a lost GPU goes to the retry decision as well as to the log.
  line => { if (signOf(line) && context.distress.length < 50) context.distress.push(line); });
  context.chrome = gl;
  let page;
  try {
    const port = await until(async () => {
      try { return (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split('\n')[0]; }
      catch (error) { if (error.code !== 'ENOENT') throw error; }
    }, 'Chrome with WebGL');
    const targets = await fetch(`http://127.0.0.1:${port}/json/list`).then(response => response.json());
    page = context.page = await channel(targets.find(target => target.type === 'page').webSocketDebuggerUrl);
    await page.call('Runtime.enable');
    await page.call('Network.enable');
    await page.call('Log.enable');
    await page.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 800, deviceScaleFactor: 1, mobile: false});
    // The 3D page has a sidebar. The checks before the directory section drive the canvas at the whole window's width, in window coordinates, so they
    // hide the sidebar; the directory section removes this and tests the real layout.
    await page.call('Page.enable');
    const hideSidebar = await page.call('Page.addScriptToEvaluateOnNewDocument', {source: `if (location.pathname === '/3d') document.addEventListener('DOMContentLoaded', () => {
      const style = document.createElement('style'); style.textContent = 'aside{display:none!important}'; document.head.append(style); });`});
    const evaluate = async (expression, ms) => {
      const result = await page.call('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true}, ms);
      if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
      return result.result.value;
    };
    const field = name => evaluate(`document.body?.dataset.${name}`);
    // The 3D page's reflections are pinned off unless a URL names a tier (ADR 0076): the ladder chooses from the measured frame time, so an
    // unpinned page could add the mirror to the water and ocean comparisons on a fast machine and not on a slow one.
    // The region bounds and labels are pinned off in the same way, so the colour and pixel comparisons below see the scene alone; the directory checks name them.
    const goto = async (url, ready) => {
      for (const pin of ['reflections', 'bounds', 'labels']) {
        if (/\/3d(\?|#|$)/.test(url) && !new RegExp(`[?&]${pin}=`).test(url)) url = url.replace(/\/3d\??/, match => match.endsWith('?') ? `/3d?${pin}=off&` : `/3d?${pin}=off`);
      }
      context.navigated = page.events.length;
      await page.call('Page.navigate', {url});
      await until(async () => await evaluate('location.href') === new URL(url).href && await evaluate(ready), url, 90000);
    };
    const responses = () => page.events.filter(event => event.method === 'Network.responseReceived').map(event => event.params.response);
    const pixels = async () => {
      const shot = await page.call('Page.captureScreenshot', {format: 'png'});
      return evaluate(`(async () => {
        const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob('${shot.data}'), c => c.charCodeAt(0))], {type: 'image/png'}));
        const canvas = new OffscreenCanvas(bitmap.width, bitmap.height);
        const context = canvas.getContext('2d');
        context.drawImage(bitmap, 0, 0);
        const {data} = context.getImageData(0, 0, bitmap.width, bitmap.height);
        let green = 0, orange = 0, blue = 0, magenta = 0, yellow = 0;
        for (let i = 0; i < data.length; i += 4) {
          const [r, g, b] = [data[i], data[i + 1], data[i + 2]];
          if (g > r + 60 && g > b + 60) green++;
          if (r > g + 60 && g > b + 25) orange++;
          if (b > r + 80 && b > g + 50) blue++;
          if (r > g + 100 && b > g + 100) magenta++;
          if (r > 180 && g > 180 && b < r - 80) yellow++;
        }
        return {green, orange, blue, magenta, yellow};
      })()`);
    };

    // How slow is this machine right now? A fixed 30-million-step loop in the page takes about REFERENCE_PROBE_MS on an idle one. Chrome's answer time and
    // every wait stretch by the ratio (never below 1, never above MAX_TIME_SCALE, so the timeouts stay bounded): the heavy blocks read whole frames in the
    // page and take as much longer as the loop does.
    const probe = await evaluate('(() => { const t = performance.now(); let s = 0; for (let i = 0; i < 3e7; i++) s += Math.sqrt(i); return performance.now() - t; })()');
    timeScale = Math.min(MAX_TIME_SCALE, Math.max(1, probe / REFERENCE_PROBE_MS));
    console.log(`[3d] machine speed probe ${Math.round(probe)} ms (${REFERENCE_PROBE_MS} ms idle): waits and Chrome's answer times are scaled by ${timeScale.toFixed(2)}.`);

    // With no location in the URL the 3D page shows what Leaflet shows first: the same centre, about the same zoom (the canvases differ a little),
    // straight down and north up (ADR 0059, Controls).
    await goto(base + '/', "String(document.querySelector('#map-subtitle')?.textContent).includes('regions')");
    const fragmentOf = async link => new URLSearchParams(new URL(await evaluate(`document.querySelector('${link}').href`)).hash.slice(1));
    await until(async () => (await fragmentOf('#viewer-links a[href^="/3d"]')).has('zoom'), 'Leaflet to publish its first view');
    const leafletFirst = await fragmentOf('#viewer-links a[href^="/3d"]');
    await goto(base + '/3d?reload=600', "document.body?.dataset.ready === 'true'");
    const first = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    assert.equal(first.pitch, -Math.PI / 2, 'the first view looks straight down');
    assert.equal(first.heading, 0, 'with north up');
    assert.ok(Math.abs(first.x - Number(leafletFirst.get('x'))) < 1e-3 && Math.abs(first.y - Number(leafletFirst.get('y'))) < 1e-3,
      `the same centre as Leaflet's first view: ${JSON.stringify([first, leafletFirst.toString()])}`);
    const firstBack = await fragmentOf('#viewer-links a:not([aria-current])');
    assert.ok(Math.abs(Number(firstBack.get('zoom')) - Number(leafletFirst.get('zoom'))) < 0.25,
      `about the same zoom as Leaflet's first view: ${firstBack.get('zoom')} and ${leafletFirst.get('zoom')}`);

    // A position in Leaflet opens the same position in 3D and the other way round.
    await goto(base + '/#x=256300&y=256128&zoom=-0.25&destination=1000,1000,44,55,66', "String(document.querySelector('#map-subtitle')?.textContent).includes('regions')");
    const toThree = await evaluate(`document.querySelector('#viewer-links a[href^="/3d"]').href`);
    assert.match(toThree, /\/3d#x=256300\.0000&y=256128\.0000&zoom=-0\.250000&destination=1000%2C1000%2C44%2C55%2C66$/);
    await evaluate(`document.querySelector('#viewer-links a[href^="/3d"]').click()`);
    await until(async () => await evaluate("location.pathname === '/3d'") && await field('ready') === 'true', '3D page', 90000);
    const view = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    assert.ok(Math.abs(view.x - 256300) < 1e-6 && Math.abs(view.y - 256128) < 1e-6, JSON.stringify(view));
    assert.equal(view.pitch, -Math.PI / 2, 'a view from 2D arrives straight down');
    assert.equal(view.heading, 0);
    const toLeaflet = new URL(await evaluate("document.querySelector('#viewer-links a:not([aria-current])').href"));
    assert.equal(toLeaflet.pathname, '/');
    const back = new URLSearchParams(toLeaflet.hash.slice(1));
    assert.ok(Math.abs(Number(back.get('x')) - 256300) < 1e-3 && Math.abs(Number(back.get('y')) - 256128) < 1e-3);
    assert.ok(Math.abs(Number(back.get('zoom')) + 0.25) < 1e-4, 'a round trip with no movement returns the same zoom: ' + back.get('zoom'));
    assert.equal(back.get('destination'), '1000,1000,44,55,66');

    // The tileset loads and its tiles render: both regions' colours are on screen and nothing failed.
    await until(async () => Number(await field('tilesLoaded')) >= 2, 'both region tiles', 90000);
    await until(async () => { const seen = await pixels(); return seen.green > 500 && seen.orange > 500 && seen.magenta > 500 && seen; },
      'both regions and the structure content drawn', 60000);
    assert.equal(await field('tilesFailed'), '0');
    // The first load's indicator is gone once the view's tiles are in (it is shown while they are outstanding, below).
    await until(() => evaluate("document.getElementById('load-progress').hidden"), 'the load indicator to clear after the first load');
    assert.equal(await field('allTilesLoaded'), 'true');
    const index = responses().find(response => response.url.endsWith('/3d/tileset.json'));
    assert.equal(index.status, 200);
    assert.equal(index.headers['Cache-Control'] ?? index.headers['cache-control'], 'no-cache');
    const tile = responses().find(response => response.url.endsWith('.glb'));
    assert.equal(tile.mimeType, 'model/gltf-binary');
    assert.equal(tile.headers['Cache-Control'] ?? tile.headers['cache-control'], 'public, max-age=31536000, immutable');
    assert.deepEqual(responses().filter(response => response.status >= 400).map(response => response.url), []);
    // The page's policy (ADR 0073): the import map's hash and nothing else inline, no eval, no workers, no WebAssembly; the page loaded under it.
    const header = response => response.headers['Content-Security-Policy'] ?? response.headers['content-security-policy'];
    const pagePolicy = header(responses().find(response => new URL(response.url).pathname === '/3d'));
    assert.match(pagePolicy, /script-src 'self' 'sha256-[A-Za-z0-9+/]{43}='/);
    assert.doesNotMatch(pagePolicy, /unsafe-eval|wasm-unsafe-eval|worker-src|'unsafe-inline'.*script-src/);
    assert.match(pagePolicy, /img-src 'self' data: blob:/);
    assert.match(header(responses().find(response => response.url.endsWith('/3d/tileset.json'))), /script-src 'self';/, 'the tiles get the 2D policy');
    assert.equal(await evaluate('anax3d.stats.reversedDepth'), await evaluate("anax3d.renderer.getContext().getExtension('EXT_clip_control') !== null"),
      'reversed depth is used exactly when the browser has EXT_clip_control');
    // The multiple-contents plugin against the real library (ADR 0073): every hook it uses is there, and the page drew a two-content node above.
    assert.deepEqual(await evaluate("import('/view3d-multicontent.js').then(m => m.missingHooks(anax3d.tiles))"), []);
    assert.equal(await evaluate("anax3d.tiles.getPluginByName('ANAX_MULTIPLE_CONTENTS') !== null"), true);
    console.log('The 3D page loaded under a Content-Security-Policy of script-src self plus its import map hash (no eval, workers or WebAssembly), ' +
      'with the multiple-contents plugin\'s hooks present in 3DTilesRendererJS.');

    // Controls (ADR 0059, Controls): Google Maps' scheme, driven with real input events. `ground(x, y)` is the tileset surface under a screen
    // point (grid metres) read from the depth buffer, so a gesture is judged by what is on screen, not by the page's own arithmetic.
    const mouse = (type, x, y, button = 'left', buttons = 1, extra = {}) =>
      page.call('Input.dispatchMouseEvent', {type, x, y, button, buttons, clickCount: 1, ...extra});
    const drag = async (from, to, button = 'left', buttons = 1, modifiers = 0) => {
      await mouse('mouseMoved', ...from, 'none', 0, {modifiers});
      await mouse('mousePressed', ...from, button, buttons, {modifiers});
      for (let step = 1; step <= 8; step++) {
        await mouse('mouseMoved', from[0] + (to[0] - from[0]) * step / 8, from[1] + (to[1] - from[1]) * step / 8, button, buttons, {modifiers});
      }
      await mouse('mouseReleased', ...to, button, 0, {modifiers});
    };
    const touch = (type, points) => page.call('Input.dispatchTouchEvent', {type, touchPoints: points.map(([x, y], id) => ({x, y, id}))});
    const keyDown = (name, modifiers = 0, text) =>
      page.call('Input.dispatchKeyEvent', {type: 'keyDown', key: name, code: name, modifiers, text, windowsVirtualKeyCode: {ArrowLeft: 37, ArrowUp: 38, ArrowRight: 39, ArrowDown: 40}[name] ?? 0});
    const keyUp = (name, modifiers = 0) => page.call('Input.dispatchKeyEvent', {type: 'keyUp', key: name, code: name, modifiers});
    const key = async (name, modifiers = 0, text) => { await keyDown(name, modifiers, text); await keyUp(name, modifiers); };
    // Hold a key for a while; the motion eases out after release, so wait for it to stop before reading the view. Settling after a move
    // may lift the camera off the ground a little, so its pitch is compared within a hundredth of a radian.
    const holdKey = async (name, modifiers = 0, milliseconds = 600) => { await keyDown(name, modifiers); await delay(milliseconds); await keyUp(name, modifiers); await delay(700); };
    const currentView = async () => JSON.parse(await evaluate('JSON.stringify(anax3d.getView())'));
    const settled = () => delay(700); // the page re-anchors and checks the ground 250 ms after a gesture
    await evaluate(`window.ground = (x, y) => {
      const box = anax3d.renderer.domElement.getBoundingClientRect();
      return anax3d.pick(x - box.left, y - box.top); // draws first if the camera has moved since the last frame
    }`);
    const ground = (x, y) => evaluate(`ground(${x}, ${y})`);
    const groundSoon = (x, y) => until(() => ground(x, y), `terrain at ${x}, ${y}`, 30000).catch(async error => {
      // (diagnostic) what the page said before it gave up
      console.log(JSON.stringify(page.events.filter(event => event.method === 'Runtime.exceptionThrown' || (event.method === 'Log.entryAdded' && event.params.entry.level !== 'info')).slice(-4)).slice(0, 2500));
      console.log(await evaluate('JSON.stringify({view: anax3d.getView(), size: [innerWidth, innerHeight, document.querySelector("#stage").clientWidth], aside: getComputedStyle(document.querySelector("aside")).display, path: location.pathname, styles: document.head.querySelectorAll("style").length, stats: anax3d.stats})'));
      throw error;
    }); // the tiles of a new view arrive a moment after it is set
    const apart = (a, b) => Math.hypot(a[0] - b[0], a[1] - b[1]);
    const PITCH_LOWEST = -Math.PI / 2 + 0.01, PITCH_HIGHEST = -0.07, STRAIGHT_DOWN = -Math.PI / 2; // dragging stops a little short of straight down
    await settled();
    const before = await currentView();

    // Arriving from 2D (Leaflet at x 256300, y 256128, zoom -0.25 above): the 2D centre is at the middle of the canvas, the ground has the 2D
    // scale (2^zoom CSS pixels per metre) there, and the pivot is on the ground the tileset has there, not a nominal height.
    const middleAt = await evaluate(`(() => { const box = anax3d.renderer.domElement.getBoundingClientRect(); return [box.left + box.width / 2, box.top + box.height / 2]; })()`);
    const middle = await ground(...middleAt);
    const wanted = 2 ** 0.25; // metres per pixel at zoom -0.25
    assert.ok(middle && apart(middle, [256300, 256128]) < 3 * wanted, `the 2D centre is at the middle of the canvas: ${JSON.stringify(middle)}`);
    const row = [await ground(middleAt[0] - 50, middleAt[1]), await ground(middleAt[0] + 50, middleAt[1])];
    const scale = apart(row[0], row[1]) / 100;
    assert.ok(Math.abs(scale / wanted - 1) < 0.04, `the ground has the 2D scale: ${scale} m per pixel against ${wanted}`);
    assert.ok(Math.abs(before.z - middle[2]) < 1, `the pivot is on the ground (${before.z} against ${middle[2]})`);

    // Left-drag pans by grabbing the ground: the point under the cursor stays under the cursor (a metre is under a pixel here).
    const grabbed = await ground(575, 400);
    assert.ok(grabbed, 'there is terrain at the middle of the first view');
    await drag([575, 400], [675, 450]);
    await settled();
    const panned = await currentView();
    assert.ok(apart([panned.x, panned.y], [before.x, before.y]) > 50, 'the view moved: ' + JSON.stringify([before, panned]));
    assert.ok(apart(await ground(675, 450), grabbed) < 2, `the grabbed point is under the cursor: ${JSON.stringify([grabbed, await ground(675, 450)])}`);
    assert.equal(panned.heading, before.heading);
    assert.equal(panned.pitch, before.pitch);

    // Right-drag rotates (horizontal moves) and tilts (vertical moves) the view; Ctrl+left-drag does the same.
    await drag([575, 400], [675, 360], 'right', 2);
    await settled();
    const orbited = await currentView();
    assert.ok(Math.sin(orbited.heading - panned.heading) > 0.1, 'dragging right turns the heading up (clockwise): ' + JSON.stringify([panned, orbited]));
    assert.ok(orbited.pitch > panned.pitch, 'dragging up tilts toward the horizon: ' + JSON.stringify([panned, orbited]));
    assert.ok(Math.abs(orbited.range / panned.range - 1) < 0.05, 'turning keeps the distance');
    await drag([575, 400], [475, 400], 'left', 1, 2);
    await settled();
    const ctrled = await currentView();
    assert.ok(Math.sin(ctrled.heading - orbited.heading) < -0.1 && Math.abs(ctrled.pitch - orbited.pitch) < 1e-6, JSON.stringify([orbited, ctrled]));

    // Pressing Ctrl during a left-drag switches it to turning at the next move, and releasing Ctrl switches it back to panning.
    await mouse('mouseMoved', 575, 400, 'none', 0);
    await mouse('mousePressed', 575, 400);
    for (let step = 1; step <= 4; step++) await mouse('mouseMoved', 575 + step * 10, 400);
    await settled();
    const midPan = await currentView();
    assert.ok(apart([midPan.x, midPan.y], [ctrled.x, ctrled.y]) > 10 && midPan.heading === ctrled.heading, 'a plain left-drag pans first');
    for (let step = 1; step <= 8; step++) await mouse('mouseMoved', 615 + step * 12, 400, 'left', 1, {modifiers: 2});
    await settled();
    const midTurn = await currentView();
    assert.ok(Math.abs(Math.sin((midTurn.heading - midPan.heading) / 2)) > 0.05, 'Ctrl pressed during the drag turns: ' + JSON.stringify([midPan, midTurn]));
    for (let step = 1; step <= 4; step++) await mouse('mouseMoved', 711 - step * 10, 400 + step * 10);
    await mouse('mouseReleased', 671, 440, 'left', 0);
    await settled();
    const midBack = await currentView();
    assert.ok(midBack.heading === midTurn.heading && apart([midBack.x, midBack.y], [midTurn.x, midTurn.y]) > 10, 'Ctrl released during the drag pans again: ' + JSON.stringify([midTurn, midBack]));

    // The tilt stops at straight down and just above the horizon, however far the drag goes.
    await drag([575, 380], [575, 20], 'right', 2);
    assert.ok(Math.abs((await currentView()).pitch - PITCH_HIGHEST) < 1e-9, 'the highest tilt is held');
    await drag([575, 100], [575, 790], 'right', 2);
    await drag([575, 100], [575, 790], 'right', 2);
    assert.ok(Math.abs((await currentView()).pitch - PITCH_LOWEST) < 1e-9, 'straight down is held');
    await settled();
    await evaluate(`anax3d.setView({x: 256256, y: 256128, z: 25, heading: 0, pitch: ${-Math.PI / 4}, range: 1184})`); // a known view again
    await settled();

    // The wheel zooms toward the cursor: the point under it stays under it.
    const aimed = await groundSoon(680, 470);
    const distance = (await currentView()).range;
    for (let tick = 0; tick < 4; tick++) {
      await page.call('Input.dispatchMouseEvent', {type: 'mouseWheel', x: 680, y: 470, deltaX: 0, deltaY: -100});
      await delay(60);
    }
    await settled();
    assert.ok((await currentView()).range < distance * 0.7, 'the wheel zoomed in');
    assert.ok(apart(await ground(680, 470), aimed) < 2, `the point under the wheel cursor stayed: ${JSON.stringify([aimed, await ground(680, 470)])}`);
    // A trackpad pinch arrives as ctrl+wheel and zooms the same way, out this time.
    const pinchStart = (await currentView()).range;
    for (let tick = 0; tick < 4; tick++) {
      await page.call('Input.dispatchMouseEvent', {type: 'mouseWheel', x: 680, y: 470, deltaX: 0, deltaY: 20, modifiers: 2});
      await delay(60);
    }
    await settled();
    assert.ok((await currentView()).range > pinchStart * 1.3, 'a ctrl+wheel pinch zoomed out');
    assert.ok(apart(await ground(680, 470), aimed) < 2, 'and kept the point under the cursor');

    // A double click zooms in toward the point: half the distance, the point still under the cursor.
    await evaluate('anax3d.setView({x: 256256, y: 256128, z: 25, heading: 0, pitch: -0.7853981633974483, range: 1184})');
    await settled();
    const pointed = await groundSoon(500, 430);
    const closer = (await currentView()).range;
    await mouse('mouseMoved', 500, 430, 'none', 0);
    for (const clickCount of [1, 2]) {
      await page.call('Input.dispatchMouseEvent', {type: 'mousePressed', x: 500, y: 430, button: 'left', buttons: 1, clickCount});
      await page.call('Input.dispatchMouseEvent', {type: 'mouseReleased', x: 500, y: 430, button: 'left', buttons: 0, clickCount});
    }
    await until(async () => (await currentView()).range < closer * 0.55, 'the double click to zoom in');
    await settled();
    const doubled = await currentView();
    assert.ok(Math.abs(doubled.range / closer - 0.5) < 0.05, JSON.stringify([closer, doubled.range]));
    assert.ok(apart(await ground(500, 430), pointed) < 2, 'the double-clicked point stayed under the cursor');

    // The keyboard, when the map has focus, as Google Maps': held Left and Right turn (Shift or not), Up and Down slide forward and back,
    // Shift+Up and Shift+Down pitch down and up, Ctrl+arrows do nothing, plus and minus zoom.
    await evaluate("document.getElementById('stage').focus()");
    const keyed = await currentView();
    await holdKey('ArrowLeft');
    const left = await currentView();
    assert.ok(Math.sin(left.heading - keyed.heading) < -0.05 && Math.abs(left.pitch - keyed.pitch) < 0.01, 'held Left turns anticlockwise: ' + JSON.stringify([keyed, left]));
    await holdKey('ArrowRight', 8);
    const turned = await currentView();
    assert.ok(Math.sin(turned.heading - left.heading) > 0.05, 'held Shift+Right turns clockwise');
    await holdKey('ArrowUp');
    const slid = await currentView();
    const moved = [slid.x - turned.x, slid.y - turned.y];
    assert.ok(Math.hypot(...moved) > 10 && slid.heading === turned.heading && Math.abs(slid.pitch - turned.pitch) < 0.01, 'held Up slides: ' + JSON.stringify([turned, slid]));
    assert.ok(moved[0] * Math.sin(turned.heading) + moved[1] * Math.cos(turned.heading) > 0.9 * Math.hypot(...moved), 'Up slides forward along the heading');
    await holdKey('ArrowUp', 2);
    assert.equal(JSON.stringify(await currentView()), JSON.stringify(slid), 'Ctrl+Up does nothing');
    await holdKey('ArrowDown', 8);
    const pitchedUp = await currentView();
    assert.ok(pitchedUp.pitch > slid.pitch, 'Shift+Down pitches the camera up, toward the horizon');
    await holdKey('ArrowUp', 8, 300);
    assert.ok((await currentView()).pitch < pitchedUp.pitch, 'Shift+Up pitches the camera down');
    await settled();
    const keyZoom = await currentView();
    await key('-', 0, '-');
    assert.ok((await currentView()).range > keyZoom.range, 'minus zooms out');
    await key('+', 8, '+');
    await key('+', 8, '+');
    assert.ok((await currentView()).range < keyZoom.range, 'plus zooms in');
    await settled();

    // The compass turns the map back to north; the tilt button toggles straight down.
    assert.notEqual((await currentView()).heading, 0);
    await evaluate("document.getElementById('compass').click()");
    await until(async () => (await currentView()).heading === 0, 'the compass to turn the map to north');
    assert.equal(await evaluate("document.getElementById('compass').getAttribute('aria-label')").then(label => label.startsWith('Compass: north is up')), true);
    await evaluate("document.getElementById('tilt-toggle').click()");
    await until(async () => (await currentView()).pitch === STRAIGHT_DOWN, 'the tilt button to look exactly straight down');
    assert.equal(await evaluate("document.getElementById('tilt-toggle').getAttribute('aria-pressed')"), 'false');
    await evaluate("document.getElementById('tilt-toggle').click()");
    await until(async () => (await currentView()).pitch > PITCH_LOWEST + 0.3, 'the tilt button to tilt again');
    await settled();
    // Home returns to the first view: the grid's regions fitted, straight down, north up.
    await evaluate("anax3d.setView({x: 256100, y: 256100, heading: 1, pitch: -0.4, range: 200})");
    await evaluate("document.getElementById('stage').focus()");
    await key('Home');
    const home = await currentView();
    assert.ok(home.pitch === STRAIGHT_DOWN && home.heading === 0 && Math.abs(home.x - first.x) < 1e-6 && Math.abs(home.y - first.y) < 1e-6 &&
      Math.abs(home.range - first.range) < 1e-6, `Home returns to the first view: ${JSON.stringify([first, home])}`);
    await settled();

    // Touch: one finger pans by grabbing the ground, two pinch, twist and tilt.
    await page.call('Emulation.setTouchEmulationEnabled', {enabled: true, maxTouchPoints: 5});
    const fingered = await ground(575, 400);
    await touch('touchStart', [[575, 400]]);
    for (let step = 1; step <= 6; step++) { await touch('touchMove', [[575 + step * 15, 400 + step * 8]]); await delay(30); }
    await touch('touchEnd', []);
    await settled();
    assert.ok(apart(await ground(665, 448), fingered) < 2, 'one finger holds the ground under it');
    const pinchFrom = await currentView();
    await touch('touchStart', [[500, 400], [650, 400]]);
    for (let step = 1; step <= 6; step++) { await touch('touchMove', [[500 - step * 20, 400], [650 + step * 20, 400]]); await delay(30); }
    await touch('touchEnd', []);
    await settled();
    const pinched = await currentView();
    assert.ok(pinched.range < pinchFrom.range * 0.8, 'a pinch zooms');
    assert.ok(Math.abs(pinched.heading - pinchFrom.heading) < 1e-6 && Math.abs(pinched.pitch - pinchFrom.pitch) < 1e-6, 'a plain pinch does not turn or tilt');
    const around = (angle) => [[575 + 80 * Math.cos(angle), 400 + 80 * Math.sin(angle)], [575 - 80 * Math.cos(angle), 400 - 80 * Math.sin(angle)]];
    await touch('touchStart', around(0));
    for (let step = 1; step <= 10; step++) { await touch('touchMove', around(step * 0.07)); await delay(30); }
    await touch('touchEnd', []);
    await settled();
    const twisted = await currentView();
    assert.ok(twisted.heading !== pinched.heading && Math.abs(twisted.pitch - pinched.pitch) < 1e-6, 'a twist turns the view: ' + JSON.stringify([pinched, twisted]));
    await touch('touchStart', [[500, 450], [650, 450]]);
    for (let step = 1; step <= 8; step++) { await touch('touchMove', [[500, 450 - step * 20], [650, 450 - step * 20]]); await delay(30); }
    await touch('touchEnd', []);
    await settled();
    assert.ok((await currentView()).pitch > twisted.pitch, 'two fingers dragged up tilt toward the horizon');
    await page.call('Emulation.setTouchEmulationEnabled', {enabled: false});

    // Limits: the distance has a floor and a ceiling, and the camera does not go under the terrain, tilted low and zoomed hard into the ramp.
    await evaluate("anax3d.setView({x: 256128, y: 256100, z: 25, heading: 0, pitch: -0.07, range: 300})");
    for (let tick = 0; tick < 14; tick++) { await page.call('Input.dispatchMouseEvent', {type: 'mouseWheel', x: 575, y: 440, deltaX: 0, deltaY: -150}); await delay(60); }
    await settled();
    const lowest = await currentView();
    assert.ok(lowest.range >= 8 - 1e-9 && lowest.range < 100, 'the distance floor: ' + lowest.range);
    const clearance = await evaluate(`(() => { const {camera, gridToWorld} = anax3d, o = gridToWorld(0, 0, 0);
      return camera.position.z - anax3d.groundHeight(camera.position.x - o.x, camera.position.y - o.y); })()`);
    assert.ok(clearance > 1, 'the camera is above the terrain under it, by ' + clearance);
    for (let tick = 0; tick < 40; tick++) { await page.call('Input.dispatchMouseEvent', {type: 'mouseWheel', x: 575, y: 400, deltaX: 0, deltaY: 300}); await delay(20); }
    await settled();
    const farthest = (await currentView()).range;
    assert.ok(farthest <= 30000 + 1e-6 && farthest > 20000, 'the distance ceiling for this small grid: ' + farthest);
    await evaluate("anax3d.setView({x: 256300, y: 256128, z: 25, heading: 0, pitch: -0.7853981633974483, range: 600})");
    await settled();
    const zoomed = await currentView();
    assert.ok(zoomed.range < 1500);
    await until(async () => (await pixels()).green > 0, 'tiles still drawn after the gestures');
    const movedLink = new URLSearchParams(new URL(await evaluate("document.querySelector('#viewer-links a:not([aria-current])').href")).hash.slice(1));
    assert.ok(Math.abs(Number(movedLink.get('x')) - zoomed.x) < 1e-3);
    assert.ok(Number(movedLink.get('zoom')) > Number(back.get('zoom')));
    assert.equal(await evaluate("document.getElementById('extension-panel').hidden && document.getElementById('extension-panel').childElementCount"), 0);
    assert.equal(await evaluate('typeof anax3d.gridToWorld + typeof anax3d.setView'), 'functionfunction');

    // A long-lived page reloads the index and rebuilds the tileset, so it never meets a file that retention removed.
    const rebuilt = base + '/3d?reload=1#x=256256&y=256128&zoom=-0.25';
    await goto(rebuilt, "document.body?.dataset.ready === 'true'");
    await until(async () => { const seen = await pixels(); return seen.orange > 500 && seen.magenta > 500; }, 'the orange region and its structure before the change', 60000);
    assert.equal(await field('tilesetReloads'), '0');
    const [, [orangeName, magentaName]] = names;
    assert.match(magentaName, /^1-1001-1000-structure-[0-9a-f]{16}\.glb$/);
    // Both contents of the node change: a new terrain and a new structure, and the superseded files go.
    const next = await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: blue, height: 40, structure: yellow}]);
    await unlink(join(folder, orangeName));      // retention has ended for the superseded tiles
    await unlink(join(folder, magentaName));
    assert.ok(!next.flat().includes(orangeName) && !next.flat().includes(magentaName));
    await until(async () => Number(await field('tilesetReloads')) >= 1, 'the page to reload the index', 30000);
    let last;
    await until(async () => {
      const seen = last = await pixels();
      return seen.blue > 500 && seen.yellow > 500 && seen.orange * 20 < seen.blue && seen.magenta * 20 < seen.yellow && seen;
    }, 'the new contents drawn and the old ones gone', 60000).catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    assert.equal(await field('tilesFailed'), '0');
    const failures = responses().filter(response => response.status >= 400).map(response => response.status + ' ' + response.url);
    assert.deepEqual(failures, []);
    const revalidated = responses().filter(response => response.url.endsWith('/3d/tileset.json'));
    assert.ok(revalidated.length >= 3, 'the index was fetched again');
    assert.equal(await field('tilesetRevision'), '2', 'polls of an unchanged index rebuild nothing');
    assert.equal(page.events.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    const logged = page.events.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level));
    assert.deepEqual(logged.map(event => event.params.entry.text), []);

    // Progressive loading and the load indicator (ADR 0059): the page places its view before the tileset has any tile, so a coarse parent
    // draws while its leaves are still in flight, the indicator shows the work outstanding, and both clear once the leaves arrive.
    const {parentName, leafNames} = await writeParentTileset(folder, {parent: yellow, leaves: [green, blue]});
    await page.call('Fetch.enable', {patterns: [{urlPattern: '*/3d/1-*', requestStage: 'Request'}]});
    const paused = () => page.events.filter(event => event.method === 'Fetch.requestPaused');
    const bar = expression => evaluate(`(() => { const bar = document.getElementById('load-progress'); return ${expression}; })()`);
    await goto(base + '/3d?reload=600#x=256256&y=256128&zoom=-0.25', "document.body?.dataset.ready === 'true'");
    await until(async () => paused().length >= 2, 'both leaf requests to be held');
    await until(async () => (await pixels()).yellow > 500, 'the parent drawn while its leaves are in flight', 60000);
    const coarse = await pixels();
    // (A few stray edge pixels of the parent's ramp can pass for a leaf's colour; a leaf drawn would be tens of thousands.)
    assert.ok(coarse.green < 500 && coarse.blue < 500 && coarse.yellow > 20 * (coarse.green + coarse.blue), 'no leaf is drawn before its content arrived: ' + JSON.stringify(coarse));
    assert.ok(responses().some(response => response.url.includes('/3d/' + parentName)), 'the parent was fetched');
    assert.notEqual(await field('initialTilesLoaded'), 'true', 'the parent drew before the first view had all its tiles');
    assert.equal(await field('ready'), 'true', 'the page was ready (view placed, tileset added) without waiting for the leaves');
    assert.equal(await bar('bar.hidden'), false, 'the indicator is showing while tiles are outstanding');
    assert.equal(await bar("bar.getAttribute('role') + '|' + bar.getAttribute('aria-label')"), 'progressbar|3D map loading');
    assert.match(await bar("bar.getAttribute('aria-valuetext')"), /^Loading 3D tiles: \d+ done, \d+ requested/);
    assert.ok(Number(await bar("bar.getAttribute('aria-valuenow')")) < 100);
    assert.match(await bar("document.getElementById('load-text').textContent"), /Loading 3D tiles/);
    assert.equal(await field('tilesBusy'), 'true');
    assert.ok(Number(await field('tilesPending')) >= 2);
    assert.equal(await evaluate("document.getElementById('load-status').textContent"), 'Loading 3D tiles');
    // Let the leaves through: they replace the parent, the indicator clears and says so once.
    for (const event of paused()) await page.call('Fetch.continueRequest', {requestId: event.params.requestId});
    await page.call('Fetch.disable');
    await until(async () => { const seen = last = await pixels(); return seen.green > 500 && seen.blue > 500 && seen.yellow * 20 < seen.green && seen; },
      'the leaves drawn in place of the parent', 60000).catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    await until(() => bar('bar.hidden'), 'the load indicator to clear');
    assert.equal(await field('tilesBusy'), 'false');
    assert.equal(await field('allTilesLoaded'), 'true');
    assert.equal(await field('initialTilesLoaded'), 'true');
    assert.equal(await evaluate("document.getElementById('load-status').textContent"), '3D tiles loaded');
    assert.equal(await field('tilesFailed'), '0');
    assert.ok(leafNames.every(name => responses().some(response => response.url.includes('/3d/' + name))));
    assert.equal(page.events.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);

    // The tile memory budget (ADR 0073, amended 2026-12-21): two such parents 2 km apart, seen together, at a budget that holds the parents and one's
    // leaves but not both's. Without the budget the view is at full detail; with it, every region is still drawn, coarser and with no hole, and the page
    // says so; closer to one of them, where its leaves fit, the detail comes back. The last budget holds nothing at all: the parents draw even so.
    await writeParentTileset(folder, {parent: yellow, leaves: [green, blue], at: [1000, 1008]});
    const pair = '#x=257280&y=256128&zoom=-1.5';
    // The ground points of the four regions, 32 m apart, where no tile is drawn.
    const holes = () => evaluate(`(() => { const found = []; for (const x of [1000, 1001, 1008, 1009]) for (let i = 16; i < 256; i += 32) for (let j = 16; j < 256; j += 32)
      if (anax3d.groundHeight(x * 256 + i, 256000 + j) === null) found.push([x, i, j]); return found; })()`);
    const settledAt = (detail, what) => until(async () => await field('allTilesLoaded') === 'true' && (await evaluate('anax3d.stats.detail')) === detail, what, 60000);
    await goto(base + '/3d?reload=599' + pair, "document.body?.dataset.ready === 'true'");
    const whole = await until(async () => { const seen = await pixels(); return await field('allTilesLoaded') === 'true' && seen.green > 2000 && seen.blue > 2000 && seen; }, 'both pairs at full detail', 60000);
    const held = await evaluate('anax3d.tiles.lruCache.cachedBytes'), one = held / 6; // two parents and four leaves, all alike in size
    assert.ok(held > 0 && whole.yellow * 20 < whole.green, JSON.stringify({held, whole}));
    assert.deepEqual(await holes(), []);
    await goto(`${base}/3d?reload=600&tileBudget=${4.5 * one / 2 ** 20}${pair}`, "document.body?.dataset.ready === 'true'");
    const reduced = await until(async () => { const seen = await pixels(); return await field('allTilesLoaded') === 'true' && seen.yellow > 2000 && seen; }, 'both parents under a short budget', 60000)
      .catch(async error => { throw new Error(`${error.message}: ${JSON.stringify([await pixels(), await evaluate('anax3d.stats')])}`); });
    assert.ok(reduced.green < 500 && reduced.blue < 500, 'coarser everywhere: ' + JSON.stringify({whole, reduced}));
    assert.deepEqual(await holes(), [], 'with no hole');
    const short = await evaluate('anax3d.stats');
    assert.deepEqual([short.detail, short.refused, short.tileBudgetSource], ['reduced', 0, 'url']);
    assert.ok(short.errorTarget > 8 && short.tileBytes <= short.tileBudget && short.tileBytes >= 1.9 * one, JSON.stringify(short));
    assert.equal(await field('tilesDetail'), 'reduced');
    assert.match(await evaluate("document.getElementById('tile-stats').textContent"), /less detail to fit/);
    await evaluate('anax3d.setView({x: 256256, y: 256128, range: 300})');
    await settledAt('full', 'the nearer pair at full detail');
    const close = await pixels();
    assert.ok(close.green > 2000 && close.blue > 2000 && close.yellow * 20 < close.green, 'the leaves are back: ' + JSON.stringify(close));
    assert.equal(await evaluate('anax3d.stats.errorTarget'), 8);
    assert.doesNotMatch(await evaluate("document.getElementById('tile-stats').textContent"), /less detail/);
    await goto(base + '/3d?reload=600&tileBudget=0.001' + pair, "document.body?.dataset.ready === 'true'");
    await settledAt('reduced', 'the smallest budget');
    const least = await pixels();
    assert.ok(least.yellow > 0.9 * reduced.yellow, 'the coarsest tiles draw whatever the budget: ' + JSON.stringify(least));
    assert.deepEqual(await holes(), []);
    assert.equal(await field('tilesFailed'), '0');
    assert.equal(page.events.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    console.log(`A view of ${Math.round(held)} bytes of tiles held to ${Math.round(4.5 * one)} was drawn coarser with no hole, said so, and got its detail back up close; one held to nothing still drew its coarsest tiles.`);
    await writeParentTileset(folder, {parent: yellow, leaves: [green, blue]});

    // Camera presets: a named preset and a custom camera put the camera exactly at the recorded eye with the viewer's 60 degree
    // vertical field of view; a bad name changes nothing and says so.
    const cameraState = `(() => {
      const {camera, gridToWorld} = anax3d;
      const spec = anax3dPresets.find(document.body.dataset.preset) ?? {region: [1001, 1000], eye: [128, 128, 300]};
      const want = gridToWorld(spec.region[0] * 256 + spec.eye[0], spec.region[1] * 256 + spec.eye[1], spec.eye[2]);
      return {eyeError: camera.position.distanceTo(want), fovy: anax3d.fovy * 180 / Math.PI, preset: document.body.dataset.preset};
    })()`;
    await goto(base + '/3d?camera=1001,1000,128,128,300,0,90', "document.body?.dataset.preset === 'custom'");
    const custom = await evaluate(cameraState);
    assert.ok(custom.eyeError < 0.01 && Math.abs(custom.fovy - 60) < 1e-6, JSON.stringify(custom));
    await until(async () => (await pixels()).blue > 500, 'the blue region seen from straight above');
    await goto(base + '/3d?preset=water-p30', "document.body?.dataset.preset === 'water-p30'");
    const named = await evaluate(cameraState);
    assert.ok(named.eyeError < 0.01 && Math.abs(named.fovy - 60) < 1e-6, JSON.stringify(named));
    const heading = await evaluate('anax3d.getView().heading');
    assert.ok(Math.abs(heading - Math.PI / 2) < 1e-9, 'water-p30 looks east');
    await delay(1500); // tiles arriving must not pull a preset to the ground, as they do for the default view
    const stayed = await evaluate(cameraState);
    assert.ok(stayed.eyeError < 0.01 && (await evaluate('anax3d.getView().pitch')) === -Math.PI / 6, 'the preset stays: ' + JSON.stringify(stayed));
    // A different canvas shape keeps the vertical field of view.
    await page.call('Emulation.setDeviceMetricsOverride', {width: 900, height: 900, deviceScaleFactor: 1, mobile: false});
    await until(async () => { await evaluate('anax3d.resize()'); return Math.abs((await evaluate(cameraState)).fovy - 60) < 1e-6; }, 'the field of view to hold at a square canvas');
    await page.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 800, deviceScaleFactor: 1, mobile: false});
    await goto(base + '/3d?preset=nowhere', "document.body?.dataset.preset === 'invalid'");
    console.log('The 3D page placed its camera from a named preset and from a custom camera, at the recorded eye and the 60 degree vertical field of view, and refused an unknown preset.');

    // Aerial perspective and sky (ADR 0064 and 0073): an index that names a look file gets the pass. Region 1000 is in dense fog (the golden
    // vectors' "fog" look), so its green goes grey with the pass on and comes back with it off; nothing is logged. Each region is a fog box from its
    // lowest ground (floor, 1/256 m) to its water plus the look's reach.
    const golden = JSON.parse(await readFile('eng/map-demo/testdata/aerial-golden.json', 'utf8'));
    const codes = name => { const {name: _, ...look} = golden.looks.find(look => look.name === name); return look; };
    const looks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 2, void: 0, sky: golden.sky,
      looks: [codes('default'), codes('fog')],
      regions: [{x: 1000, y: 1000, floor: 20 * 256, water: 0, cells: [1, 4096]}, {x: 1001, y: 1000, floor: 40 * 256, water: 0, cells: [0, 4096]}]}));
    const lookName = `environment-${createHash('sha256').update(looks).digest('hex').slice(0, 16)}.json`;
    await writeFile(join(folder, lookName), looks);
    await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: blue, height: 40}]);
    // The index with the look file, and optionally the ocean (ADR 0070: the void is one more fog box and a water plane at the ocean's height).
    const writeIndexWithLooks = async ocean => {
      const withLooks = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
      withLooks.root.extras = {anaximander: {environment: lookName, ...(ocean ? {ocean: {height: 20}} : {})}};
      await writeFile(join(folder, 'tileset.json.tmp'), JSON.stringify(withLooks));
      await rename(join(folder, 'tileset.json.tmp'), join(folder, 'tileset.json'));
    };
    await writeIndexWithLooks(false);
    const eventsBefore = page.events.length;
    await goto(base + '/3d?reload=600#x=256256&y=256128&zoom=-0.25', "document.body?.dataset.ready === 'true'");
    const lookState = await until(async () => { const state = await evaluate('anax3d.aerial'); return state.file === lookName && state; }, 'the look file loaded');
    assert.deepEqual([lookState.looks, lookState.regions, lookState.ocean, lookState.on, lookState.requested, lookState.mode], [2, 2, null, true, true, null], JSON.stringify(lookState));
    await until(async () => { const seen = last = await pixels(); return seen.blue > 500 && seen.green < 50 && seen; }, 'the fog region greyed by the pass', 60000)
      .catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    await evaluate('anax3d.setAerial(false)');
    assert.deepEqual(await evaluate('[anax3d.aerial.on, anax3d.aerial.requested]'), [false, false]);
    await until(async () => { const seen = last = await pixels(); return seen.green > 500 && seen; }, 'the fog region green again with the pass off', 60000)
      .catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    await evaluate("anax3d.setAerial('sky')");
    assert.deepEqual(await evaluate('[anax3d.aerial.on, anax3d.aerial.mode]'), [true, 'sky'], 'a diagnostic mode is the pass in a mode');
    await evaluate('anax3d.setAerial(true)');
    await goto(base + '/3d?reload=600&aerial=off#x=256256&y=256128&zoom=-0.25', "document.body?.dataset.ready === 'true'");
    assert.deepEqual(await evaluate('[anax3d.aerial.requested, anax3d.aerial.on]'), [false, false], '?aerial=off is read and the pass is not drawn');
    await until(async () => { const seen = last = await pixels(); return seen.green > 500 && seen; }, 'the fog region unhazed with ?aerial=off', 60000)
      .catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    const lookResponse = responses().find(response => response.url.endsWith('/3d/' + lookName));
    assert.equal(lookResponse.status, 200);
    assert.equal(lookResponse.mimeType, 'application/json');
    assert.equal(lookResponse.headers['Cache-Control'] ?? lookResponse.headers['cache-control'], 'public, max-age=31536000, immutable');
    // With the pass on the same page, with the 24-bit depth buffer of the fallback: it greys the fog region too.
    await goto(base + '/3d?reload=600&depth=standard#x=256256&y=256128&zoom=-0.25', "document.body?.dataset.ready === 'true'");
    assert.equal(await evaluate('anax3d.stats.reversedDepth'), false, '?depth=standard forces the 24-bit buffer');
    await until(async () => { const seen = last = await pixels(); return seen.blue > 500 && seen.green < 50 && seen; }, 'the fog region greyed with standard depth', 60000)
      .catch(error => { throw new Error(`${error.message}: ${JSON.stringify(last)}`); });
    const later = page.events.slice(eventsBefore);
    assert.equal(later.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    assert.deepEqual(later.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level))
      .map(event => event.params.entry.text), []);
    console.log('The 3D page loaded the look file the index names, hazed a fog region with the aerial pass (reversed and 24-bit depth), showed it unhazed with the pass off ' +
      'or ?aerial=off, took the diagnostic modes, and logged nothing.');

    // The pass against the JS reference (view3d-aerial.js, which the golden vectors pin): for a grid of pixels the drawn colour (the 'sky' mode: no haze), the
    // ray and the drawn distance (the depth readback) go through pathPieces and apply, and the result must be what the shader drew. The page and the reference
    // differ only in float32 against double arithmetic and the 8-bit quantisation of the input and the output; the pre-agreed tolerance for that is 1/255 per
    // channel on average and a few levels at the worst pixel (a tone table's flat stretch turns one input level into several).
    const COMPARE = `(async () => {
      const ref = await import('/view3d-aerial.js'), controls = await import('/view3d-controls.js');
      const parsed = ref.parseLookFile(await (await fetch('/3d/${lookName}')).json(), {ocean: OCEAN});
      const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, THREE = anax3d.THREE, camera = anax3d.camera;
      const grab = mode => { anax3d.setAerial(mode); anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
      const base = grab('sky'), on = grab(true);
      const view = anax3d.getView(), eye = controls.cameraPosition(view), ty = Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2), tx = ty * camera.aspect;
      let n = 0, hazedPixels = 0, drawnPixels = 0, skyPixels = 0, worst = 0, sum = 0, skipped = 0;
      for (let j = 0; j < 20; j++) for (let i = 0; i < 32; i++) {
        const cx = (i + 0.5) / 32 * (w - 1), cy = (j + 0.5) / 20 * (h - 1), p = (h - 1 - Math.round(cy)) * w + Math.round(cx), o = p * 4;
        const ndcX = 2 * (Math.round(cx) + 0.5) / w - 1, ndcY = 1 - 2 * (Math.round(cy) + 0.5) / h;
        const world = new THREE.Vector3(ndcX, ndcY, 0.5).unproject(camera);
        const dir = world.sub(camera.position).normalize().toArray();
        const e = new THREE.Vector3(ndcX * tx, ndcY * ty, -1).normalize().toArray();
        const hit = anax3d.pick((Math.round(cx) + 0.5) * anax3d.renderer.domElement.clientWidth / w, (Math.round(cy) + 0.5) * anax3d.renderer.domElement.clientHeight / h);
        const drawn = hit !== null, distance = drawn ? Math.hypot(hit[0] - eye[0], hit[1] - eye[1], hit[2] - eye[2]) : Infinity;
        const {dist, pieces} = ref.pathPieces(parsed, eye, dir, distance);
        // A pixel on a depth step (silhouette) may read another sample than the readback did: only pixels whose neighbours agree in depth are compared.
        const surface = Number.isFinite(dist) ? ref.lookAt(parsed, eye[0] + dir[0] * dist, eye[1] + dir[1] * dist) : parsed.void;
        const shown = pieces.length === 0 ? [0, 1, 2].map(c => base[o + c] / 255) :
          ref.apply([0, 1, 2].map(c => base[o + c] / 255), parsed.looks[surface], pieces.map(([look, length]) => [parsed.looks[look], length]), dir, e);
        // Skip the rare pixel of a silhouette: the readback and the shader sample the same texel, but the colour of an anti-aliased edge blends two surfaces.
        let edge = false;
        for (const [dx, dy] of [[-2, 0], [2, 0], [0, -2], [0, 2]]) { const q = ((h - 1 - Math.round(cy) + dy) * w + Math.round(cx) + dx) * 4; if (q >= 0 && q < w * h * 4 && Math.max(Math.abs(base[q] - base[o]), Math.abs(base[q + 1] - base[o + 1]), Math.abs(base[q + 2] - base[o + 2])) > 40) edge = true; }
        if (edge) { skipped++; continue; }
        n++;
        if (drawn) drawnPixels++; else skyPixels++;
        if (pieces.length) hazedPixels++;
        let d = 0;
        for (let c = 0; c < 3; c++) d = Math.max(d, Math.abs(shown[c] * 255 - on[o + c]));
        worst = Math.max(worst, d);
        sum += d;
      }
      anax3d.setAerial(true);
      return JSON.stringify({n, skipped, hazedPixels, drawnPixels, skyPixels, worst, mean: sum / Math.max(1, n)});
    })()`;
    const compareView = async (camera, label, ocean) => {
      await goto(base + '/3d?reload=600&camera=' + camera, "document.body?.dataset.preset === 'custom'");
      await until(async () => (await evaluate('anax3d.aerial')).on && await field('allTilesLoaded') === 'true', 'the view loaded for the reference comparison');
      await delay(500);
      const result = JSON.parse(await evaluate(COMPARE.replace('OCEAN', String(ocean))));
      assert.ok(result.n > 300 && result.hazedPixels > result.n / 10, `${label}: enough pixels went through fog: ${JSON.stringify(result)}`);
      assert.ok(result.worst <= 1.5 && result.mean <= 0.5, `${label}: the pass matches the JS reference within float32 and 8-bit rounding: ${JSON.stringify(result)}`);
      return result;
    };
    const compared = [];
    for (const camera of ['1000,1000,128,-600,300,0,25', '1000,1000,256,128,700,0,90']) compared.push(await compareView(camera, camera, null));
    // The 24-bit depth buffer of the fallback decodes the same distances.
    await goto(base + '/3d?reload=600&depth=standard&camera=1000,1000,300,-300,2500,0,40', "document.body?.dataset.preset === 'custom'");
    await until(async () => (await evaluate('anax3d.aerial')).on && await field('allTilesLoaded') === 'true', 'the standard-depth view loaded');
    await delay(500);
    const standard = JSON.parse(await evaluate(COMPARE.replace('OCEAN', 'null')));
    assert.ok(standard.n > 300 && standard.worst <= 1.5 && standard.mean <= 0.5, `standard depth matches the JS reference: ${JSON.stringify(standard)}`);
    // With the ocean (ADR 0070) the void outside the regions is a fog box with a water plane at the ocean's height; the pass must agree with the
    // reference for it too.
    await writeIndexWithLooks(true);
    const oceanCompared = await compareView('1000,1000,128,-600,300,0,25', 'with the ocean', 20);
    assert.equal((await evaluate('anax3d.aerial')).ocean, 20);
    console.log(`The haze pass matched the JS reference on ${compared.map(r => r.n).join(' + ')} + ${standard.n} (24-bit depth) + ${oceanCompared.n} (with the ocean's void box) pixels, ` +
      `worst ${Math.max(...compared.map(r => r.worst), standard.worst, oceanCompared.worst)} of 255.`);

    // From far away (ADR 0064), every pixel where nothing is drawn and whose ray crosses no fog box is exactly the sky the pass
    // draws there (the void has no box and no water), sky seen through a region's box is hazed by it, and moving the camera 3 m changes the
    // haze only near silhouettes and box edges (no blocks jumping as rays cross regions).
    await writeIndexWithLooks(false);
    const CHECK = `(${(() => {
      const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
      const grab = mode => { anax3d.setAerial(mode); anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
      const diff = (a, b, i) => Math.max(Math.abs(a[i] - b[i]), Math.abs(a[i + 1] - b[i + 1]), Math.abs(a[i + 2] - b[i + 2]));
      // The mask diagnostic: red 255 where something was drawn, with log2 of its distance (/32, 16 bits) in green and blue; red 128 for sky
      // seen through a fog box, 0 for clear sky.
      const logd = (m, p) => (m[p * 4 + 1] * 256 + m[p * 4 + 2]) / 65535 * 32;
      const kind = (m, p) => m[p * 4] > 192 ? 2 : m[p * 4] > 64 ? 1 : 0;
      const mask = grab('mask'), sky = grab('sky'), on = grab(true);
      let clear = 0, bad = 0, worst = 0, boxed = 0, hazed = 0;
      for (let i = 0; i < w * h * 4; i += 4) {
        const k = kind(mask, i / 4);
        if (k === 0) { clear++; const d = diff(on, sky, i); if (d > 1) bad++; worst = Math.max(worst, d); }
        if (k === 1) { boxed++; if (diff(on, sky, i) > 1) hazed++; }
      }
      // Stability: the haze terms at the camera, 1.5 m and 3 m east of it, away from silhouettes and depth edges (a 3-pixel band around any
      // neighbour step of more than 2 % in distance in any render) and from pixels whose own distance changed by more than 1 %. The haze
      // may change (a box face seen nearly edge-on changes the length inside it quickly), but continuously: the middle render must lie
      // halfway between the other two. A block that jumps as a sample crosses a boundary breaks that; a smooth change does not.
      const haze1 = grab('haze');
      const view = anax3d.getView(); anax3d.setView({x: view.x + 1.5});
      const maskM = grab('mask'), hazeM = grab('haze');
      anax3d.setView({x: view.x + 3});
      const mask2 = grab('mask'), haze2 = grab('haze');
      anax3d.setView({x: view.x});
      // Box edges are silhouettes too: where sky is seen through boxes, a sharp step in the haze between neighbours is one.
      const step = (m, hz, p, q) => kind(m, p) !== kind(m, q) || (kind(m, p) === 2 && Math.abs(logd(m, p) - logd(m, q)) > 0.03) ||
        (kind(m, p) === 1 && Math.max(Math.abs(hz[p * 4] - hz[q * 4]), Math.abs(hz[p * 4 + 1] - hz[q * 4 + 1]), Math.abs(hz[p * 4 + 2] - hz[q * 4 + 2])) > 12);
      const edge = new Uint8Array(w * h), r = 3;
      for (let y = 0; y < h; y++) for (let x = 0; x < w; x++) {
        const p = y * w + x;
        const near = q => step(mask, haze1, p, q) || step(maskM, hazeM, p, q) || step(mask2, haze2, p, q);
        if ((x + 1 < w && near(p + 1)) || (y + 1 < h && near(p + w)))
          for (let dy = -r; dy <= r + 1; dy++) for (let dx = -r; dx <= r + 1; dx++) { const xx = x + dx, yy = y + dy; if (xx >= 0 && yy >= 0 && xx < w && yy < h) edge[yy * w + xx] = 1; }
      }
      let compared = 0, unstable = 0, worstMove = 0, worstJump = 0;
      for (let p = 0; p < w * h; p++) {
        const k = kind(mask, p), i = p * 4;
        if (edge[p] || k === 0 || k !== kind(maskM, p) || k !== kind(mask2, p) || (k === 2 && Math.abs(logd(mask, p) - logd(mask2, p)) > 0.015)) continue;
        compared++;
        worstMove = Math.max(worstMove, diff(haze1, haze2, i));
        const jump = Math.max(...[0, 1, 2].map(c => Math.abs(hazeM[i + c] - (haze1[i + c] + haze2[i + c]) / 2)));
        if (jump > 4) unstable++;
        worstJump = Math.max(worstJump, jump);
      }
      anax3d.setAerial(true);
      return JSON.stringify({w, h, clear, bad, worst, boxed, hazed, compared, unstable, worstMove, worstJump});
    }).toString()})()`;
    for (const camera of ['1000,1000,128,-1469.5,603.4,0,20', '1000,1000,256,-4202.1,2522,0,30', '1000,1000,256,128,5000,0,90']) {
      await goto(base + '/3d?reload=600&camera=' + camera, "document.body?.dataset.preset === 'custom'");
      await until(async () => (await evaluate('anax3d.aerial')).on && await field('allTilesLoaded') === 'true', 'the far view loaded');
      const check = JSON.parse(await evaluate(CHECK));
      assert.ok(check.clear > 1000, 'the far view shows the void: ' + JSON.stringify(check));
      assert.equal(check.bad, 0, 'no clear-sky pixel differs from the sky: ' + JSON.stringify(check));
      // Sky seen through a box is hazed by it (a ray that only grazes a box edge may change by a level or less).
      assert.ok(check.boxed > 0 && check.hazed > check.boxed / 2, 'sky through the fog boxes is hazed: ' + JSON.stringify(check));
      // At most 0.5 %: on the development grid the residue (0.1 to 0.23 %) is sub-pixel structures inside dense fog seen from kilometres away,
      // silhouettes whose depth step is under the 2 % edge test but whose length in fog changes the haze.
      assert.ok(check.unstable <= check.compared * 0.005, 'the haze changes continuously under a 3 m move: ' + JSON.stringify(check));
    }
    console.log('From 1.7 km and 5 km every clear-sky pixel was the sky the pass draws, sky through the fog boxes was hazed, and the haze ' +
      'changed continuously under a 3 m camera move.');
    // The ocean's index again for the checks that follow (the look file's ocean height is reported).
    await writeIndexWithLooks(true);
    await goto(base + '/3d?reload=600#x=256256&y=256128&zoom=-0.25', "document.body?.dataset.ready === 'true'");
    const oceanState = await until(async () => { const state = await evaluate('anax3d.aerial'); return state.file === lookName && state; }, 'the look file loaded with the ocean');
    assert.deepEqual([oceanState.looks, oceanState.regions, oceanState.ocean, oceanState.on], [2, 2, 20, true], JSON.stringify(oceanState));

    // Water (ADRs 0068 and 0076): region 1000 has a patterned bed at 10 m under water at 20 m and a side pane on
    // its west edge (over the void), region 1001 is land. The water normal map is one tilted normal, so the surface bends the view ray by a known amount,
    // and the bed's pattern shows where the bent ray reads it. The page names the normal map and reads its look, and draws the water and the
    // pane with its own pass over the scene.
    const waterGolden = JSON.parse(await readFile('eng/map-demo/testdata/water-golden.json', 'utf8'));
    const {name: _defaultName, ...defaultLook} = waterGolden.looks.find(look => look.name === 'default');
    const waterLooks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 4, void: 0, sky: waterGolden.sky, looks: [defaultLook],
      regions: [{x: 1000, y: 1000, floor: 10 * 256, water: 20 * 256, cells: [0, 4096]}, {x: 1001, y: 1000, floor: 40 * 256, water: 20 * 256, cells: [0, 4096]}]}));
    const waterLookName = `environment-${createHash('sha256').update(waterLooks).digest('hex').slice(0, 16)}.json`;
    await writeFile(join(folder, waterLookName), waterLooks);
    const tilted = [160, 128, 250];
    const normal = png(4, 4, () => [...tilted, 255]);
    const normalName = `water-normal-${createHash('sha256').update(normal).digest('hex').slice(0, 16)}.png`;
    await writeFile(join(folder, normalName), normal);
    await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: green, height: 40}]);
    // The bed: triangle waves in red across (a 32 m period) and in green along (48 m), smooth, so a texel's error moves the colour by little.
    const wave = (k, period) => Math.abs(((k % period) + period) % period - period / 2) / (period / 2);
    const bedPattern = (x, y) => [110 + Math.round(120 * wave(x, 8)), 50 + Math.round(80 * wave(y, 12)), 40, 255];
    // The depth code is the bed's depth, 10 m (64 m x (101 / 255)^2 = 10.04 m): the bed trace reads the bed's height from it.
    const DEPTH_CODE = 101;
    // The bed's sun share is 1 over the west half of the tile (property columns 0 and 1) and 0 over the east half (in the bed's shadow).
    const waterGlb = waterTile({bed: bedPattern, baked: [0, 0, 255], bedHeight: 10, waterHeight: 20, depthCode: DEPTH_CODE, lit: 255, sun: x => (x < 2 ? 255 : 0),
      pane: [5, 30, 50]});
    const tileName = `1-1000-1000-${createHash('sha256').update(waterGlb).digest('hex').slice(0, 16)}.glb`;
    await writeFile(join(folder, tileName), waterGlb);
    const waterIndex = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
    waterIndex.root.children[0].content = {uri: tileName};
    waterIndex.root.extras = {anaximander: {environment: waterLookName, waterNormal: normalName}};
    const writeIndex = async index => {
      await writeFile(join(folder, 'tileset.json.tmp'), typeof index === 'string' ? index : JSON.stringify(index));
      await rename(join(folder, 'tileset.json.tmp'), join(folder, 'tileset.json'));
    };
    await writeIndex(waterIndex);
    const waterEvents = page.events.length;
    await goto(base + '/3d?reload=600&camera=1000,1000,256,128,700,0,90', "document.body?.dataset.preset === 'custom'");
    await until(async () => { const state = await evaluate('anax3d.water'); return state.values && state.normalMap === normalName && state; }, 'the water look and normal map loaded');
    await until(async () => await field('allTilesLoaded') === 'true', 'the water view loaded');
    const waterState = await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.meshes === 2 && state; }, 'the water pass on');
    assert.deepEqual([waterState.requested, waterState.mode, waterState.materials], [true, null, 2]);
    // The renderer reads the index text the page fetched: one request for tileset.json per page load.
    const indexRequests = page.events.slice(waterEvents).filter(event => event.method === 'Network.responseReceived' && event.params.response.url.endsWith('/3d/tileset.json'));
    assert.equal(indexRequests.length, 1, 'the tileset index is fetched once, by the page, and handed to the renderer');
    // The drawn water against the JS reference (view3d-water-ray.js: waterRay, over traceBed, the march and Snell's law, and shadeOverScene of view3d-water.js, which
    // the golden vectors pin to WaterView), at a grid of pixels. The reference follows the shader's ray: the view ray through the pixel's centre, bent at the
    // surface's tilted wave normal or the pane's face, traced to the tile's bed and marched through the opaque depth for anything standing nearer
    //, walked through the water, and bent again (or totally reflected) where it leaves through the top plane. The depth it
    // reads is the scene's, worked out for the texel a direction falls in (region 1000's bed at 10 m, region 1001's ramp), and the colour behind is what
    // the opaque pass drew at the sample's texel, or at the bed point's place for the bed (a frame drawn with the water's meshes hidden). A pixel whose reads land beside a silhouette may show either side and is left out. The same pixels are also
    // shaded with the unbent ray (`straight`): refraction must matter in these views. With `terms` the pixels are the diagnostic instead: the path / 64 m
    // (1 for nothing behind), the property depth / 64 m and the lit share. The haze is off while it reads.
    // `land`: region 1001's ramp with region 1000's water behind it, farther than the depth tolerance: it shows what the opaque pass drew.
    const WATER_COMPARE = terms => `(async () => {
      const [water, aerial, logic, ray3, wall] = await Promise.all(['water', 'aerial', 'logic', 'water-ray', 'wall'].map(name => import('/view3d-' + name + '.js')));
      const parsed = aerial.parseLookFile(await (await fetch('/3d/${waterLookName}')).json());
      const look = parsed.looks[0], voidLook = parsed.looks[parsed.void];
      const {renderer, camera, scene} = anax3d;
      const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, canvas = renderer.domElement;
      const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
      anax3d.setAerial(false);
      anax3d.setWater(true);
      const hidden = [];
      scene.traverse(m => { if (m.isMesh && m.visible && (m.userData.anaxKind === 'water' || m.userData.anaxKind === 'pane')) { m.visible = false; hidden.push(m); } });
      const opaque = grab();
      for (const m of hidden) m.visible = true;
      anax3d.setWater(${terms ? "'terms'" : 'true'});
      const data = grab();
      const [near, far] = anax3d.stats.planes, reversed = anax3d.stats.reversedDepth;
      // The camera in grid metres (the engine's world is the grid less its origin) and the frame the shader projects with.
      camera.updateMatrixWorld();
      const shift = anax3d.gridToWorld(0, 0, 0), m = camera.matrixWorld.elements;
      const eye = [m[12] - shift.x, m[13] - shift.y, m[14] - shift.z];
      const unit = a => { const l = Math.hypot(...a); return a.map(c => c / l); };
      const right = unit([m[0], m[1], m[2]]), up = unit([m[4], m[5], m[6]]), forward = unit([-m[8], -m[9], -m[10]]);
      const tanY = Math.tan(camera.fov * Math.PI / 360), tanX = tanY * camera.aspect;
      const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
      const clampTo = (k, n) => Math.min(Math.max(k, 0), n - 1);
      // The camera ray through a texel's centre (j from the bottom, as GL reads), and the texel a direction falls in (the shader's uv, read nearest).
      const rayOf = (i, j, dx = 0, dy = 0) => { const x = (2 * (i + 0.5 + dx) / w - 1) * tanX, y = (2 * (j + 0.5 + dy) / h - 1) * tanY; return unit([0, 1, 2].map(k => right[k] * x + up[k] * y + forward[k])); };
      const texelAt = dir => { const fz = Math.max(dot(dir, forward), 1e-6); return [(0.5 + 0.5 * dot(dir, right) / (fz * tanX)) * w, (0.5 + 0.5 * dot(dir, up) / (fz * tanY)) * h]; };
      const texelOf = dir => { const [x, y] = texelAt(dir); return [clampTo(Math.floor(x), w), clampTo(Math.floor(y), h)]; };
      // Off the screen (the shader's screenOf): behind the eye, or outside the drawing buffer.
      const offScreen = dir => { const [x, y] = texelAt(dir); return !(dot(dir, forward) > 0) || x < 0 || y < 0 || x > w || y > h; };
      // A sample within a tenth of a texel of a texel's side may be read on either side in float32: the pixel is left out (\`tie\`).
      const onSide = dir => texelAt(dir).some(c => Math.abs(c - Math.round(c)) < 0.1);
      // What the opaque pass drew along a camera ray: region 1000's bed (10 m) or region 1001's ramp (0 m at its south edge to 40 m at its north).
      const hitOf = d => {
        let t = Infinity, what = 'none';
        if (d[2] < 0) {
          const s = (10 - eye[2]) / d[2], x = eye[0] + d[0] * s, y = eye[1] + d[1] * s;
          if (x >= 256000 && x <= 256256 && y >= 256000 && y <= 256256) { t = s; what = 'bed'; }
        }
        const slope = 40 / 256, across = d[2] - slope * d[1];
        if (Math.abs(across) > 1e-12) {
          const s = (slope * (eye[1] - 256000) - eye[2]) / across, x = eye[0] + d[0] * s, y = eye[1] + d[1] * s;
          if (s > 0 && s < t && x >= 256256 && x <= 256512 && y >= 256000 && y <= 256256) { t = s; what = 'ramp'; }
        }
        // The ramp's skirt (ADR 0075): its west edge hangs from the ramp's height to the floor; above region 1000's bed it faces the water.
        if (d[0] > 0) {
          const s = (256256 - eye[0]) / d[0], y = eye[1] + d[1] * s, z = eye[2] + d[2] * s;
          if (s > 0 && s < t && y >= 256000 && y <= 256256 && z >= 10 && z <= slope * (y - 256000)) { t = s; what = 'skirt'; }
        }
        return {t, what};
      };
      // The 24-bit buffer holds the window depth in steps of 1 / (2^24 - 1): the depth the shader reads is the step's (reversed float depth is kept as it is).
      const stepped = z => {
        if (reversed || !Number.isFinite(z)) return z;
        const r = Math.round((0.5 * ((far + near) / (far - near) - 2 * far * near / ((far - near) * z)) + 0.5) * 16777215) / 16777215;
        return 2 * near * far / ((far + near) - (2 * r - 1) * (far - near));
      };
      const depthAt = (i, j, dx = 0, dy = 0) => { const d = rayOf(i, j, dx, dy), hit = hitOf(d); return {z: stepped(hit.t * dot(d, forward)), what: hit.what, t: hit.t}; };
      // The bend fades out toward the screen's edge (the shader's edgeFade at the shown texel).
      const fade = dir => { const [x, y] = texelAt(dir); return water.edgeFade(x / w, y / h); };
      // The depth as one of the four samples of a multisampled pixel would hold it (the resolve keeps one sample, not the pixel's centre).
      const sampledAlong = (dx, dy) => dir => offScreen(dir) ? NaN : (([i, j]) => depthAt(i, j, dx, dy).z)(texelOf(dir));
      let unsure = false;
      const sceneAlong = dir => {
        if (offScreen(dir)) return NaN;
        const [i, j] = texelOf(dir), here = depthAt(i, j);
        for (const [a, b] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) if (depthAt(clampTo(i + a, w), clampTo(j + b, h)).what !== here.what) unsure = true;
        return here.z;
      };
      const wave = [${tilted.join(', ')}].map(c => c / 255 * 2 - 1);
      const surfaceNormal = water.refractionNormal(wave, wave, wave, look.water), face = [-1, 0, 0];
      const waterIn = (cx, cy) => cy === 1000 && (cx === 1000 || cx === 1001) ? 20 : null;
      const colourAt = (buffer, [i, j]) => [0, 1, 2].map(k => buffer[(j * w + i) * 4 + k]);
      // The bed trace: the tile's bed, the water's top less the property texture's depth. The drape the shader reads at a bed point is
      // what the opaque pass drew there: the opaque frame read between its texel centres at the point's place, where the camera sees that point.
      const bed = {x0: 256000, y0: 256000, size: 256, heightAt: () => 20 - water.depthOf(${DEPTH_CODE} / 255)};
      const colourBetween = (buffer, dir) => {
        const [x, y] = texelAt(dir), x0 = clampTo(Math.floor(x - 0.5), w), y0 = clampTo(Math.floor(y - 0.5), h), x1 = clampTo(x0 + 1, w), y1 = clampTo(y0 + 1, h);
        const fx = Math.min(Math.max(x - 0.5 - x0, 0), 1), fy = Math.min(Math.max(y - 0.5 - y0, 0), 1);
        const [a, b, c, d] = [[x0, y0], [x1, y0], [x0, y1], [x1, y1]].map(t => colourAt(buffer, t));
        return [0, 1, 2].map(k => (a[k] * (1 - fx) + b[k] * fx) * (1 - fy) + (c[k] * (1 - fx) + d[k] * fx) * fy);
      };
      const toBed = point => unit([0, 1, 2].map(k => point[k] - eye[k]));
      // A bed point the camera does not see (something nearer along its camera ray), or off the screen: its colour is unknown to the reference.
      // So is one whose texels (those read between and one round them, which the multisampled resolve may blend) are not all the bed.
      const bedHidden = point => {
        const d = toBed(point), seen = hitOf(d);
        if (offScreen(d) || seen.what !== 'bed' || Math.abs(seen.t - Math.hypot(...point.map((c, k) => c - eye[k]))) > 0.5) return true;
        const [x, y] = texelAt(d), i0 = Math.floor(x - 0.5), j0 = Math.floor(y - 0.5);
        for (let i = i0 - 1; i <= i0 + 2; i++) for (let j = j0 - 1; j <= j0 + 2; j++) if (depthAt(clampTo(i, w), clampTo(j, h)).what !== 'bed') return true;
        return false;
      };
      const blank = () => ({n: 0, worst: 0, sum: 0, straight: 0, seen: 0, deep: 0, unsure: 0, tie: 0, refracted: 0, fellBack: 0});
      const out = {surface: blank(), pane: {...blank(), sliver: [], far: [], below: [], mirror: []}, land: {n: 0, worst: 0, sum: 0, ramp: 0, unsure: 0, close: 0}};
      for (let j = 0; j < 48; j++) for (let i = 0; i < 64; i++) {
        const cx = Math.round((i + 0.5) / 64 * (w - 1)), cy = Math.round((j + 0.5) / 48 * (h - 1)), row = h - 1 - cy, o = (row * w + cx) * 4;
        const hit = anax3d.pick((cx + 0.5) * canvas.clientWidth / w, (cy + 0.5) * canvas.clientHeight / h);
        if (!hit) continue;
        const v = rayOf(cx, row), drawn = [...data.slice(o, o + 3)];
        unsure = false;
        const sceneZ = sceneAlong(v);
        // What the pixel shows, from the scene's planes along its ray, confirmed by the pick's distance (within its depth precision far away).
        const picked = Math.hypot(...hit.map((c, k) => c - eye[k])), near_ = t => Math.abs(picked - t) < Math.max(0.05, 5e-4 * t);
        const ramp = hitOf(v);
        if (ramp.what === 'ramp') out.land.ramp++;
        if (ramp.what === 'ramp' && near_(ramp.t)) {
          // Land: the ramp, with region 1000's water surface behind it along the ray by more than the tolerance the engine pushes the opaque depth back by.
          const tWater = v[2] < 0 ? (20 - eye[2]) / v[2] : Infinity, wx = eye[0] + v[0] * tWater, wy = eye[1] + v[1] * tWater;
          if (unsure) { out.land.unsure++; continue; }
          if (!(tWater > ramp.t) || wx < 256000 || wx > 256256 || wy < 256000 || wy > 256256) continue;
          const zRamp = ramp.t * dot(v, forward), zWater = tWater * dot(v, forward);
          if (zWater - zRamp <= 1.05 * logic.depthTolerance(zWater, near, far, reversed) + 0.01) { out.land.close++; continue; }
          const d = Math.max(...colourAt(opaque, [cx, row]).map((c, k) => Math.abs(c - drawn[k])));
          out.land.n++; out.land.worst = Math.max(out.land.worst, d); out.land.sum += d;
          continue;
        }
        const tSurface = v[2] < 0 ? (20 - eye[2]) / v[2] : Infinity, tPane = v[0] > 0 ? (256000 - eye[0]) / v[0] : Infinity;
        const at = t => [0, 1, 2].map(k => eye[k] + v[k] * t), s_ = at(tSurface), q_ = at(tPane);
        const surface = s_[0] > 256000.5 && s_[0] < 256255.5 && s_[1] > 256000.5 && s_[1] < 256255.5 && near_(tSurface);
        const pane = !surface && q_[1] > 256000.5 && q_[1] < 256255.5 && q_[2] > 10.1 && q_[2] < 19.7 && near_(tPane);
        if (!surface && !pane) continue;
        const distance = surface ? (20 - eye[2]) / v[2] : (256000 - eye[0]) / v[0];
        const p = [0, 1, 2].map(k => eye[k] + v[k] * distance), fragZ = distance * dot(v, forward);
        const normal = pane ? face : surfaceNormal;
        const follow = (on, along = sceneAlong) => ray3.waterRay({view: v, distance, forward, normal, pane, sceneZ: along(v), on, fade, eye, top: 20},
          {sceneAlong: along, bed, waterIn, exitNormal: () => surfaceNormal, ocean: null, bottom: wall.wallBottom(parsed), clear: ray3.clearLength(look.water.thick)});
        const followed = follow(true);
        const r = out[pane ? 'pane' : 'surface'];
        // The reference holds only A's colours: a bed point the camera does not see is unknown to it.
        if (followed.behind?.bed && bedHidden(followed.behind.bed)) unsure = true;
        if (unsure) { r.unsure++; continue; }
        if (followed.behind?.sample && onSide(followed.behind.sample)) { r.tie++; continue; }
        // A close call (\`tie\`): the march's thickness and plane tests decide on margins the GPU's resolved depth (one sample of four, not the pixel's
        // centre) can cross where the depth changes fast across a pixel (a bed seen at a grazing angle): what the pixel shows (the kind of thing, the
        // reason, a total reflection) must not change with the depth read 0.2 % nearer or farther, nor, with its path in the water (within 1 m),
        // with the depth read at a sample's place instead of the centre.
        // (Where the last bisections fall moves the sample by a texel or so; the smooth bed keeps that within the tolerance.)
        const outcome = f => JSON.stringify([f.ends, f.legs.length, f.bend?.reflected ?? null]);
        const settled = outcome(followed);
        const scaled = [0.998, 1.002].map(k => dir => sceneAlong(dir) * k);
        // Both at once, too: a bisection's read can fall within centimetres of the ray at a sample's place, and which side it falls on picks the
        // bracket the march refines (measured on SwiftShader: a pane's reflected march read 3 cm behind the ray at the resolved sample, took it as in
        // front, and ended past the thickness where the reference hits).
        const sampled = [[-0.375, -0.125], [0.125, -0.375], [-0.125, 0.375], [0.375, 0.125]].flatMap(([dx, dy]) => [1, 0.998, 1.002]
          .map(k => k === 1 ? sampledAlong(dx, dy) : dir => sampledAlong(dx, dy)(dir) * k));
        const scaledTie = scaled.find(along => outcome(follow(true, along)) !== settled);
        const sampledTie = !scaledTie && sampled.find(along => { const f = follow(true, along); return outcome(f) !== settled || Math.abs(Math.min(f.path, 1e6) - Math.min(followed.path, 1e6)) > 1; });
        if (scaledTie || sampledTie) {
          r.tie++;
          if (!r.tieAt) { const f = follow(true, scaledTie ?? sampledTie); r.tieAt = {settled, other: outcome(f), path: [followed.path, f.path], cx, cy}; }
          continue;
        }
        const expect = f => {
          const seen = f.seen, path = f.path, sky = Boolean(f.behind?.sky);
          const shown = sky ? water.skyAt(parsed.sky, voidLook.light, f.behind.sky) : f.behind?.bed ? colourBetween(opaque, toBed(f.behind.bed)).map(c => c / 255)
            : colourAt(opaque, texelOf(f.behind?.sample ?? v)).map(c => c / 255);
          const shade = path_ => water.shadeOverScene({view: v, distance, path: path_, lit: 1, behind: shown, w1: wave, w2: wave, w3: wave, pane, glintSlope: water.GLINT_SLOPE,
            normal: pane ? face : undefined, meniscus: pane ? water.meniscusWeight(20 - p[2], 2 * fragZ * tanY / h) : 0}, look, look.water, voidLook, parsed.sky);
          const colour = ${terms} ? [seen ? Math.min(Math.max(path, water.MIN_THICKNESS) / 64, 1) : 1, pane ? 0 : (${DEPTH_CODE} / 255) ** 2, pane ? 0 : 1]
            : f.share < 1 ? shade(null).map((c, k) => c + (shade(path)[k] - c) * f.share) : shade(seen ? path : null);
          return {colour: colour.map(c => c * 255), path, seen, sky, shown};
        };
        const e = expect(followed);
        const d = Math.max(...e.colour.map((c, k) => Math.abs(c - drawn[k])));
        if (!${terms}) r.straight += Math.max(...expect(follow(false)).colour.map((c, k) => Math.abs(c - drawn[k])));
        if (d > r.worst) r.worstAt = {hit: hit.map(c => +c.toFixed(2)), cx, cy, ends: followed.ends, reflected: followed.bend?.reflected ?? null, path: +e.path.toFixed(2),
          expected: e.colour.map(Math.round), drawn, shownTexel: followed.behind?.sample ? texelAt(followed.behind.sample).map(c => +c.toFixed(2)) : null,
          legs: followed.legs.map(l => [l.from.map(c => +c.toFixed(2)), l.dir.map(c => +c.toFixed(4)), +l.length.toFixed(2)]), size: [w, h]};
        r.n++; r.worst = Math.max(r.worst, d); r.sum += d; r[e.seen ? 'seen' : 'deep']++; r[followed.legs[0].dir === v ? 'fellBack' : 'refracted']++;
        if (followed.bend) r[followed.bend.reflected ? 'reflected' : 'leftTop'] = (r[followed.bend.reflected ? 'reflected' : 'leftTop'] ?? 0) + 1;
        if (pane && e.seen && !e.sky && e.path < 4) r.sliver.push([drawn, e.shown.map(c => Math.round(c * 255)), +e.path.toFixed(2)]);
        if (pane && !e.seen) r.far.push(drawn);
        if (pane && e.sky && Math.abs(followed.air.from[2] - 20) < 1e-6) r.below.push(drawn); // the sky through the water's surface
        if (pane && followed.bend?.reflected) r.mirror.push(drawn);
      }
      anax3d.setWater(true);
      anax3d.setAerial(true);
      for (const r of Object.values(out)) { r.mean = r.sum / Math.max(1, r.n); if ('straight' in r) r.straight /= Math.max(1, r.n); }
      return JSON.stringify(out);
    })()`;
    // `needs`: the kinds the caller relies on, which must have pixels (no check passes with nothing to compare).
    // `ties`: how many pixels left out as close calls or beside silhouettes the view may have per pixel compared.
    // Refraction is on by default (the bed trace): the compare checks the bent path, the bed trace and the second bend against the JS
    // reference.
    const compareWater = async (terms, label, needs, worst = 4, ties = 1, mean = 1.5) => {
      const result = JSON.parse(await evaluate(WATER_COMPARE(terms)));
      const brief = () => JSON.stringify(result, (key, value) => ['sliver', 'far', 'below', 'mirror'].includes(key) ? value.length : value);
      for (const kind of needs) assert.ok(result[kind].n > 0, `${label}${terms ? ' (terms)' : ''}: the view has ${kind} pixels to compare: ${brief()}`);
      for (const kind of ['surface', 'pane']) {
        const r = result[kind];
        if (r.n === 0) continue;
        assert.ok(r.worst <= worst && r.mean <= mean, `${label}${terms ? ' (terms)' : ''}: the ${kind} is drawn as the JS reference says: ${brief()}`);
        assert.ok(r.unsure + r.tie <= ties * r.n, `${label}: most of the ${kind} is compared: ${brief()}`);
      }
      if (result.land.n) assert.ok(result.land.worst <= 2, `${label}: land in front of the water shows what the opaque pass drew: ${brief()}`);
      return result;
    };
    // Refraction must matter where it is checked: the unbent ray's shading misses the drawn pixels by far more than the bent ray's.
    const bends = (r, label) => assert.ok(r.straight > 3 * r.mean && r.straight > 2 && r.refracted > r.n / 2,
      `${label}: the drawn water follows the bent ray, not the straight one: ${JSON.stringify({n: r.n, mean: r.mean, straight: r.straight, refracted: r.refracted, fellBack: r.fellBack})}`);
    const counts = r => ({n: r.n, worst: +r.worst.toFixed(2), mean: +r.mean.toFixed(2), straight: +(r.straight ?? 0).toFixed(2), unsure: r.unsure, tie: r.tie, refracted: r.refracted,
      ...(r.reflected ? {reflected: r.reflected} : {})});
    // Straight down from 700 m over the boundary between region 1000 (water) and region 1001 (land): the water over the bed, the terms, and the tile's own
    // water with the pass off.
    // Refraction is on by default, and the region's water draws no clipped source: it traces its bed.
    const byDefault = JSON.parse(await evaluate('JSON.stringify({on: anax3d.refraction.on, planes: anax3d.stats.refractionPlanes ?? 0})'));
    assert.deepEqual(byDefault, {on: true, planes: 0}, 'refraction is on by default and draws no refraction source');
    const down = await compareWater(false, 'straight down', ['surface']);
    // (About a quarter of the 192 water samples land within a tenth of a texel of a texel's side and are left out as ties; how many moves with where the
    // bent rays land: 142 at REFRACT_SLOPE 0.5.)
    assert.ok(down.surface.n > 120 && down.surface.seen === down.surface.n, 'straight down, the bed is behind all the water: ' + JSON.stringify(down.surface));
    const downTerms = await compareWater(true, 'straight down', ['surface']);
    assert.ok(downTerms.surface.n > 120, JSON.stringify(downTerms.surface));
    // ADR 0087: the bed caustics. They are on by default, following the reflection ladder (pinned off here: the procedural lines),
    // a bed hit is marked in B's alpha, and over the one-normal map (no wave varies, so every tier's gain is 1 everywhere) the frame drawn with each
    // pinned tier is the frame drawn without them, byte for byte. The patterns are traced in the background after the map loads.
    await until(async () => (await evaluate('anax3d.caustics')).layer, 'the caustic patterns of the one-normal map traced');
    const CAUSTIC_FRAMES = `(async () => {
      const {renderer} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
      const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
      anax3d.setAerial(false);
      anax3d.setWater(true);
      grab();
      const byDefault = anax3d.caustics;
      anax3d.setCaustics(false);
      const off = grab(), stateOff = anax3d.caustics, tiers = {};
      for (const tier of ['layers', 'fine', 'procedural']) {
        anax3d.setCaustics(tier);
        const on = grab(), state = anax3d.caustics;
        let differ = 0;
        for (let k = 0; k < on.length; k++) if ((k & 3) !== 3 && on[k] !== off[k]) differ++;
        tiers[tier] = {on: state.on, tier: state.tier, requested: state.requested, layer: state.layer, water: state.water, bedShare: state.bedShare, differ};
      }
      anax3d.setCaustics('auto');
      grab();
      const auto = anax3d.caustics;
      anax3d.setAerial(true);
      const brief = s => ({on: s.on, tier: s.tier, requested: s.requested, ladder: s.ladder, layer: s.layer, water: s.water, bedShare: s.bedShare, buildMs: s.buildMs});
      return JSON.stringify({byDefault: brief(byDefault), stateOff: brief(stateOff), tiers, auto: brief(auto), unknown: anax3d.setCaustics('sparkle'), retired: anax3d.setCaustics('gain')});
    })()`;
    const flatCaustics = JSON.parse(await evaluate(CAUSTIC_FRAMES));
    console.log(`[3d] caustic tiers over the one-normal map: ${JSON.stringify(flatCaustics)}`);
    const {byDefault: causticDefault, stateOff: causticOff, auto: causticAuto} = flatCaustics;
    assert.ok(causticDefault.on && causticDefault.requested === 'auto' && causticDefault.ladder === 'off' && causticDefault.tier === 'procedural'
      && causticAuto.tier === 'procedural' && causticAuto.requested === 'auto', `the caustics follow the ladder by default (off: procedural): ${JSON.stringify(flatCaustics)}`);
    assert.ok(!causticOff.on && causticOff.tier === 'off' && causticOff.bedShare === 0 && flatCaustics.unknown === false && flatCaustics.retired === false,
      `the caustic switch and its report: ${JSON.stringify(flatCaustics)}`);
    for (const [tier, state] of Object.entries(flatCaustics.tiers)) {
      assert.ok(state.on && state.tier === tier && state.requested === tier && state.layer && state.water > 1000 && state.bedShare > 0.5, `${tier} pinned: ${JSON.stringify(state)}`);
      assert.equal(state.differ, 0, `${tier}: over a map with no varying wave, the caustics change no byte`);
    }
    // `?caustics=off` draws no caustics (the water as before the bed caustics: the shader without CAUSTICS, the 2D map) whatever the ladder.
    await goto(base + '/3d?reload=600&caustics=off&reflections=best&camera=1000,1000,256,128,700,0,90', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the water view with caustics off loaded');
    const pinnedOff = await until(async () => { const c = await evaluate('anax3d.caustics'); return c.layer && c; }, 'the patterns traced with caustics off');
    assert.ok(!pinnedOff.on && pinnedOff.tier === 'off' && pinnedOff.requested === 'off' && pinnedOff.ladder === 'best', `?caustics=off: ${JSON.stringify(pinnedOff)}`);
    // Then a map whose waves vary only at its finest two levels: a period of 4 texels whose mean (every level from 1 down) is the one tilted normal, so
    // straight down at 700 m (every layer read at level 1 or coarser) the view ray bends exactly as before while the caustic patterns traced from it
    // carry a gain. At each pinned tier the caustic diagnostic (red k' / 4, green the sun share, blue the fade) is checked against the JS reference
    // (causticGain of view3d-caustics.js on patterns traced from the same bytes for the same look) at every bed hit of the lit west and shadowed east
    // quarters; the shadowed quarter carries no caustic (the frame with caustics on is the frame with them off there), and the lit one does.
    const ripple = [1, -1, -1, 1], RIPPLE = 40;
    const rippleRgb = (x, y) => [tilted[0] + RIPPLE * ripple[x % 4], tilted[1] + RIPPLE * ripple[y % 4], tilted[2], 255];
    const rippled = png(64, 64, rippleRgb);
    const rippledName = `water-normal-${createHash('sha256').update(rippled).digest('hex').slice(0, 16)}.png`;
    await writeFile(join(folder, rippledName), rippled);
    await writeIndex({...waterIndex, root: {...waterIndex.root, extras: {anaximander: {environment: waterLookName, waterNormal: rippledName}}}});
    const waterView = base + '/3d?reload=600&camera=1000,1000,256,128,700,0,90';
    await goto(waterView, "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the rippled water view loaded');
    await until(async () => { const state = await evaluate('anax3d.water'); return state.normalMap === rippledName && state.on && state.meshes === 2 && state; }, 'the rippled normal map loaded');
    await until(async () => (await evaluate('anax3d.caustics')).layer, 'the rippled map\'s caustic patterns traced');
    // ADR 0095: frames keep coming while the page loads. The same view loaded once more with the ladder pinned at its top (the most programs), watched from its
    // first line: no program's first use comes before the browser reported it done, no draw makes a program that was not prepared, the tiles' pictures come as
    // bitmaps in strips, the caustics from the worker, and the page's own thread is hardly ever held for long. Counted, not timed, but for the last, which is
    // generous: software WebGL compiles and draws on the same processors as the page.
    {
      const watching = await page.call('Page.addScriptToEvaluateOnNewDocument', {source: `if (location.pathname === '/3d') {
        const seen = window.loadingSeen = {early: [], elements: 0, bitmaps: 0, frames: 0, tasks: [], states: {}}, proto = WebGL2RenderingContext.prototype, done = new WeakSet();
        const COMPLETE = 0x91B1, ask = proto.getProgramParameter;
        Error.stackTraceLimit = 30;
        // The program's name (three.js writes its material's into the source) and who asked, once a program.
        const early = program => {
          if (done.has(program)) return;
          done.add(program);
          const name = (seen.context.getAttachedShaders(program) ?? []).map(shader => seen.context.getShaderSource(shader).match(/#define SHADER_NAME (.*)/)?.[1]).find(Boolean);
          seen.early.push((name ?? 'unnamed') + ' by ' + new Error().stack.split('\\n').map(line => line.trim().split(' ')[1]).filter(caller => /^(?!WebGL|proto|early)[\\w.]+$/.test(caller)).slice(-6).join(' < '));
        };
        proto.getProgramParameter = function (program, name) {
          const answer = ask.call(this, program, name);
          seen.context ??= this;
          if (name === COMPLETE) { if (answer) done.add(program); } else early(program);
          return answer;
        };
        for (const name of ['getProgramInfoLog', 'getActiveUniform', 'getUniformLocation', 'getActiveAttrib', 'getAttribLocation', 'useProgram']) {
          const own = proto[name];
          proto[name] = function (program, ...rest) { seen.context ??= this; if (program) early(program); return own.call(this, program, ...rest); };
        }
        const upload = proto.texSubImage2D;
        proto.texSubImage2D = function (...given) { const from = given.at(-1); if (from instanceof HTMLImageElement) seen.elements++; if (from instanceof ImageBitmap) seen.bitmaps++; return upload.apply(this, given); };
        const tick = () => { seen.frames++; const {tilesBusy, programsBusy, allTilesLoaded} = document.body?.dataset ?? {}; seen.states[[tilesBusy, programsBusy, allTilesLoaded]] = true; requestAnimationFrame(tick); };
        requestAnimationFrame(tick);
        new PerformanceObserver(list => { for (const task of list.getEntries()) seen.tasks.push(Math.round(task.duration)); }).observe({type: 'longtask', buffered: true});
      }`});
      await goto(waterView.replace('?', '?reflections=best&'), "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the watched view loaded');
      const seen = JSON.parse(await evaluate(`JSON.stringify({...loadingSeen, context: null, parallel: anax3d.renderer.extensions.has('KHR_parallel_shader_compile'), stats: anax3d.stats, water: anax3d.water.on,
        caustics: anax3d.caustics, tier: anax3d.reflections.tier})`));
      await page.call('Page.removeScriptToEvaluateOnNewDocument', {identifier: watching.identifier});
      const long = seen.tasks.filter(ms => ms > 1000 * timeScale).length;
      console.log(`[3d] while loading: ${JSON.stringify({frames: seen.frames, tasks: seen.tasks.length, longest: Math.max(0, ...seen.tasks), overASecond: long, early: seen.early.length, bitmaps: seen.bitmaps, programs: seen.stats.programsHeld, parallel: seen.parallel})}`);
      assert.deepEqual([seen.water, seen.tier, seen.caustics.layer, seen.caustics.tier], [true, 'best', true, 'layers'], 'loaded means drawn with everything the view asks for');
      if (seen.parallel) assert.deepEqual([...new Set(seen.early)], [], 'nothing asks for a program before the browser says it is done');
      assert.equal(seen.stats.programsMissed, 0, 'no draw compiled anything');
      assert.deepEqual([seen.stats.compiling, seen.stats.programsMaking, seen.stats.picturesPending], [false, 0, 0]);
      assert.equal(seen.caustics.worker, true, 'the policy lets the page\'s own worker trace the caustics');
      assert.ok(seen.bitmaps > 0 && seen.elements <= 1, `the tiles' pictures are bitmaps; only the normal map is an image element: ${seen.bitmaps} and ${seen.elements}`);
      assert.ok(Object.keys(seen.states).some(state => state.endsWith('true,false')), `the page said it was still making programs: ${Object.keys(seen.states)}`);
      assert.ok(long <= 2, `the page's thread was held for over a second ${long} times: ${seen.tasks}`);
      assert.ok(seen.frames > 20, `${seen.frames} frames during the load`);

      // The context lost and restored: the page loads its tiles again and draws the same picture.
      const LOOK = `(async () => { anax3d.bench(2); const gl = anax3d.renderer.getContext(), b = new Uint8Array(gl.drawingBufferWidth * gl.drawingBufferHeight * 4);
        gl.readPixels(0, 0, gl.drawingBufferWidth, gl.drawingBufferHeight, gl.RGBA, gl.UNSIGNED_BYTE, b);
        return [...new Uint8Array(await crypto.subtle.digest('SHA-256', b))].map(x => x.toString(16).padStart(2, '0')).join(''); })()`;
      const intact = await evaluate(LOOK), revision = Number(await field('tilesetRevision'));
      await evaluate(`(async () => { const lose = anax3d.renderer.getContext().getExtension('WEBGL_lose_context'); lose.loseContext(); await new Promise(resolve => setTimeout(resolve, 200)); lose.restoreContext(); })()`);
      await until(async () => Number(await field('tilesetRevision')) > revision && await field('allTilesLoaded') === 'true' && await evaluate('anax3d.water.on && anax3d.caustics.layer'), 'the tiles loaded again after the context was restored');
      assert.equal(await evaluate(LOOK), intact, 'the same picture with the restored context');
      console.log('The 3D page drew nothing it had not made ready while loading, and came back whole from a lost WebGL context.');
      await goto(waterView, "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the rippled water view loaded again');
    }
    // ADR 0096: the renderer's own tiles with KTX2 pictures and vertices of 16 bits (Ktx2TileTests), against the same tiles with a JPEG and PNG pictures. They draw the
    // same view but for the pictures' loss; the pictures stay in the card's block format and weigh what they take there; a card without one gets plain texels at their
    // whole weight; where no worker can run, the page says so and draws the shapes; and a tile that goes takes its textures with it.
    {
      const index = await readFile(join(folder, 'tileset.json'));
      const publish = async kind => {
        const contents = [];
        for (const part of ['terrain', 'structure']) {
          const bytes = await readFile(`eng/map-demo/testdata/${kind}-${part}.glb`);
          const name = `1-1000-1000-${part === 'structure' ? 'structure-' : ''}${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
          await writeFile(join(folder, name), bytes);
          contents.push({uri: name});
        }
        const box = [128, 128, 1024, 128, 0, 0, 0, 128, 0, 0, 0, 1024];
        await writeIndex({asset: {version: '1.1'}, geometricError: 1024, root: {geometricError: 512, refine: 'REPLACE', boundingVolume: {box: [256128, 256128, 1024, 128, 0, 0, 0, 128, 0, 0, 0, 1024]},
          children: [{contents, geometricError: 0, boundingVolume: {box}, transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 256000, 256000, 0, 1]}]}});
        return contents.map(content => content.uri);
      };
      const views = ['1000,1000,128,-60,120,0,30', '1000,1000,128,128,400,0,90', '1000,1000,128,-400,900,0,40'];
      const FRAME = `(() => { anax3d.bench(2); const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, b = new Uint8Array(w * h * 4), out = [];
        gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b);
        for (let y = 4; y < h; y += 8) for (let x = 4; x < w; x += 8) out.push(...b.subarray((y * w + x) * 4, (y * w + x) * 4 + 3));
        return JSON.stringify({out, stats: anax3d.stats, notice: document.getElementById('notice').textContent, textures: anax3d.renderer.info.memory.textures}); })()`;
      const look = async (view, extra = '') => {
        await goto(base + `/3d?reload=1&${extra}camera=${view}`, "document.body?.dataset.preset === 'custom'");
        await until(async () => await field('allTilesLoaded') === 'true', `the pictures' view ${view}`);
        return JSON.parse(await evaluate(FRAME));
      };
      const off = (a, b) => { let sum = 0, far = 0; a.out.forEach((v, i) => { const d = Math.abs(v - b.out[i]); sum += d; if (d > 24) far++; }); return {mean: sum / a.out.length, far: far / a.out.length}; };
      await publish('plain');
      const plain = [];
      for (const view of views) plain.push(await look(view));
      assert.deepEqual([plain[0].stats.picturesCompressed, plain[0].stats.pictureFormat], [0, null]);
      const named = await publish('ktx2'), seen = page.events.length;
      const compressed = [];
      for (const [i, view] of views.entries()) {
        const frame = await look(view), d = off(frame, plain[i]);
        assert.ok(new Set(frame.out).size > 40, 'the stripes are drawn');
        assert.ok(d.mean < 2.5 && d.far < 0.01, `${view}: as with the plain pictures: ${JSON.stringify(d)}`);
        compressed.push(frame);
      }
      const {stats} = compressed[0];
      assert.deepEqual([stats.picturesCompressed, stats.failed, compressed[0].notice], [2, 0, '']);
      assert.notEqual(stats.pictureFormat, null);
      const answers = page.events.slice(seen).filter(event => event.method === 'Network.responseReceived').map(event => event.params.response);
      assert.match(header(answers.find(response => new URL(response.url).pathname === '/3d')), /script-src 'self' 'sha256-[^;]*;/);
      assert.doesNotMatch(header(answers.find(response => new URL(response.url).pathname === '/3d')), /wasm/, 'the page\'s policy allows no WebAssembly');
      // A card with no block format: the browser's extensions hidden from the page.
      const hidden = await page.call('Page.addScriptToEvaluateOnNewDocument', {source: `if (location.pathname === '/3d') { const own = WebGL2RenderingContext.prototype.getExtension;
        WebGL2RenderingContext.prototype.getExtension = function (name) { return /compress/i.test(name) ? null : own.call(this, name); }; }`});
      const unpacked = await look(views[0]);
      await page.call('Page.removeScriptToEvaluateOnNewDocument', {identifier: hidden.identifier});
      assert.deepEqual([unpacked.stats.pictureFormat, unpacked.stats.picturesCompressed, unpacked.stats.failed], ['RGBA', 2, 0]);
      assert.ok(off(unpacked, compressed[0]).mean < 1.5, 'the same picture from plain texels');
      const texels = (unpacked.stats.tileBytes - stats.tileBytes) / (stats.pictureFormat === 'RGBA' ? 1 : /ETC2|BC1/.test(stats.pictureFormat) ? 3.5 : 3);
      if (stats.pictureFormat !== 'RGBA') assert.ok(texels > 128 * 128 * 4 / 3 && unpacked.stats.tileBytes > 2 * stats.tileBytes, `plain texels weigh what they are: ${unpacked.stats.tileBytes} and ${stats.tileBytes} bytes`);
      // No worker at all: said once, and the shapes stand.
      const broken = await page.call('Page.addScriptToEvaluateOnNewDocument', {source: `if (location.pathname === '/3d') { const Own = Worker; window.Worker = function (url, ...rest) { if (String(url).includes('basis')) throw new Error('not here'); return new Own(url, ...rest); }; }`});
      const bare = await look(views[0]);
      await page.call('Page.removeScriptToEvaluateOnNewDocument', {identifier: broken.identifier});
      assert.match(bare.notice, /WebAssembly/);
      assert.deepEqual([bare.stats.failed, bare.stats.picturesCompressed, bare.stats.loaded >= 1], [0, 0, true]);
      // The tiles replaced on an open page, there and back: nothing stays behind on the card.
      const first = await look(views[0]);
      for (const kind of ['plain', 'ktx2']) {
        const revision = Number(await field('tilesetRevision'));
        await publish(kind);
        await until(async () => Number(await field('tilesetRevision')) > revision && await field('allTilesLoaded') === 'true', `the ${kind} tiles in their place`);
      }
      const last = JSON.parse(await until(async () => { const text = await evaluate(FRAME); return JSON.parse(text).textures <= first.textures && text; }, 'the replaced tiles\' textures to go'));
      assert.deepEqual([last.stats.tileBytes, off(last, first).mean], [first.stats.tileBytes, 0]);
      console.log(`[3d] KTX2 pictures (ADR 0096): ${stats.pictureFormat}, ${stats.tileBytes} bytes a view against ${plain[0].stats.tileBytes} with plain pictures; ${JSON.stringify(compressed.map((frame, i) => +off(frame, plain[i]).mean.toFixed(2)))} levels off on average.`);
      for (const name of named) await stat(join(folder, name));
      await writeFile(join(folder, 'tileset.json'), index);
      await goto(waterView, "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the rippled water view after the KTX2 tiles');
      await until(async () => { const state = await evaluate('anax3d.water'); return state.normalMap === rippledName && state.on && state.meshes === 2 && state; }, 'its water');
      await until(async () => (await evaluate('anax3d.caustics')).layer, 'its caustic patterns');
    }
    const CAUSTIC_COMPARE = `(async () => {
      const [water, aerial, caustics] = await Promise.all([import('/view3d-water.js'), import('/view3d-aerial.js'), import('/view3d-caustics.js')]);
      const parsed = aerial.parseLookFile(await (await fetch('/3d/${waterLookName}')).json());
      const lw = parsed.looks[0].water;
      const {renderer, camera} = anax3d;
      const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
      const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
      anax3d.setAerial(false);
      anax3d.setCaustics(false);
      const off = grab(), frames = {};
      for (const tier of ['layers', 'fine', 'procedural']) {
        anax3d.setCaustics(tier);
        anax3d.setWater('caustic');
        const diag = grab();
        anax3d.setWater(true);
        frames[tier] = {diag, on: grab()};
      }
      anax3d.setCaustics('auto');
      anax3d.setAerial(true);
      // The patterns from the map's bytes (rows from the image's top), as the page traces them, for the look it traced them for.
      const rgb = new Uint8Array(64 * 64 * 3), ripple = [${ripple.join(', ')}];
      for (let y = 0; y < 64; y++) for (let x = 0; x < 64; x++) rgb.set([${tilted[0]} + ${RIPPLE} * ripple[x % 4], ${tilted[1]} + ${RIPPLE} * ripple[y % 4], ${tilted[2]}], 3 * (y * 64 + x));
      const patterns = await caustics.causticPatterns(rgb, 64, anax3d.caustics.trace);
      camera.updateMatrixWorld();
      const shift = anax3d.gridToWorld(0, 0, 0), m = camera.matrixWorld.elements;
      const eye = [m[12] - shift.x, m[13] - shift.y, m[14] - shift.z];
      const unit = a => { const l = Math.hypot(...a); return a.map(c => c / l); };
      const right = unit([m[0], m[1], m[2]]), up = unit([m[4], m[5], m[6]]), forward = unit([-m[8], -m[9], -m[10]]);
      const tanY = Math.tan(camera.fov * Math.PI / 360), tanX = tanY * camera.aspect;
      const rayOf = (i, j) => { const x = (2 * (i + 0.5) / w - 1) * tanX, y = (2 * (j + 0.5) / h - 1) * tanY; return unit([0, 1, 2].map(k => right[k] * x + up[k] * y + forward[k])); };
      const onWater = (i, j) => { const v = rayOf(i, j), t = (20 - eye[2]) / v[2]; return [0, 1, 2].map(k => eye[k] + v[k] * t); };
      const rx = Math.floor(eye[0] / 256), ry = Math.floor(eye[1] / 256), phases = water.wavePhases(rx, ry);
      const mean = [${tilted.join(', ')}].map(c => c / 255 * 2 - 1), bent = water.refractionNormal(mean, mean, mean, lw);
      const depth = water.depthOf(${DEPTH_CODE} / 255);
      const result = {trace: anax3d.caustics.trace};
      for (const tier of Object.keys(frames)) {
        const {diag, on} = frames[tier], out = {lit: {n: 0, worst: 0, within: 0, strong: 0, moved: 0, kMin: 9, kMax: 0}, shadow: {n: 0, worst: 0, within: 0, changed: 0}, skipped: 0};
        for (let j = 1; j < h - 1; j++) for (let i = 1; i < w - 1; i++) {
          const p = onWater(i, j), v = rayOf(i, j);
          if (!(v[2] < 0)) continue;
          const t = water.refract(v, bent), s = depth / -t[2], bed = [p[0] + t[0] * s, p[1] + t[1] * s];
          const lx = bed[0] - 256000, ly = bed[1] - 256000, zone = lx > 8 && lx < 88 ? 'lit' : lx > 168 && lx < 248 ? 'shadow' : null;
          if (!zone || !(ly > 8 && ly < 248) || p[0] < 256004 || p[0] > 256252 || p[1] < 256004 || p[1] > 256252) continue;
          const o = (j * w + i) * 4;
          // The shader's footprint: the position's screen derivatives, grown along the path; every view layer read at level 1 or coarser.
          const gx = [0, 1].map(k => onWater(i + 1, j)[k] - p[k]), gy = [0, 1].map(k => onWater(i, j + 1)[k] - p[k]);
          const local = [p[0] - rx * 256, p[1] - ry * 256];
          if (water.LAYERS.some(sc => water.layerLod(local, phases.warp, sc, gx, gy, 64) < 1.25)) { out.skipped++; continue; }
          const dist = Math.hypot(...p.map((c, k) => c - eye[k]));
          const foot = Math.max(Math.hypot(...gx), Math.hypot(...gy)) * (dist + s) / dist;
          const g = caustics.causticGain(patterns, {x: bed[0] - rx * 256, y: bed[1] - ry * 256, depth, sun: lw.light, lean: lw.lean, phases, foot, tier});
          const fade = water.causticFade(lw.thick, g.path), kp = 1 + (g.k - 1) * fade;
          const expected = [kp / 4, zone === 'lit' ? 1 : 0, fade].map(c => Math.min(Math.max(c, 0), 1) * 255);
          const d = Math.max(...expected.map((c, k) => Math.abs(c - diag[o + k])));
          const r = out[zone];
          r.n++;
          if (d <= 3) r.within++;
          if (d > r.worst) { r.worst = d; r.worstAt = {i, j, bed: [+lx.toFixed(2), +ly.toFixed(2)], expected: expected.map(Math.round), drawn: [...diag.slice(o, o + 3)], lods: g.lods.map(l => +l.toFixed(2))}; }
          if (zone === 'lit') { r.kMin = Math.min(r.kMin, kp); r.kMax = Math.max(r.kMax, kp); if (Math.abs(kp - 1) > 0.1) r.strong++; }
          const moved = Math.max(...[0, 1, 2].map(k => Math.abs(on[o + k] - off[o + k])));
          if (zone === 'shadow') out.shadow.changed = Math.max(out.shadow.changed, moved);
          else if (moved > 2) out.lit.moved++;
        }
        result[tier] = out;
      }
      return JSON.stringify(result);
    })()`;
    const caustics = JSON.parse(await evaluate(CAUSTIC_COMPARE));
    console.log(`[3d] caustics against the JS reference: ${JSON.stringify(caustics)}`);
    // The traced tiers match the reference at every pixel. The procedural lines are point-sampled, unfiltered ridges: a ridge a fraction of a pixel
    // wide lands on one side of a pixel centre or the other with float rounding, so they are held to the reference at nine pixels in ten. At 700 m
    // the finest layer is read at its coarsest levels, whose mean is 1: the `fine` tier draws its pattern only nearer (checked below).
    for (const tier of ['layers', 'fine', 'procedural']) {
      const c = caustics[tier];
      assert.ok(c.lit.n > 500 && c.shadow.n > 500, `${tier}: the caustic view has lit and shadowed bed to compare: ${JSON.stringify(c)}`);
      if (tier === 'procedural') {
        assert.ok(c.lit.within >= 0.9 * c.lit.n && c.shadow.within >= 0.9 * c.shadow.n, `${tier}: the caustic diagnostic is the JS reference's within 3 levels at nine pixels in ten: ${JSON.stringify(c)}`);
      } else {
        assert.ok(c.lit.worst <= 3 && c.shadow.worst <= 3, `${tier}: the caustic diagnostic is the JS reference's within 3 levels: ${JSON.stringify(c)}`);
      }
      if (tier !== 'fine') assert.ok(c.lit.strong > c.lit.n / 10 && c.lit.moved > c.lit.n / 10, `${tier}: the lit bed carries a caustic: ${JSON.stringify(c)}`);
      assert.equal(c.shadow.changed, 0, `${tier}: the shadowed bed carries no caustic: the frame with caustics on is the frame with them off there`);
    }
    // Close and straight down over the lit quarter (4 m above the water, 10 m over the bed: a footprint under 2 cm, where the finest layer's
    // ripple-made network still stands at its finest levels) each tier patterns the bed: the diagnostic's red (k' / 4) leaves 1 / 4 at a tenth of
    // the lit pixels or more.
    await goto(base + '/3d?reload=600&camera=1000,1000,48,128,24,0,90', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the close rippled water view loaded');
    await until(async () => (await evaluate('anax3d.caustics')).layer, 'the close view\'s caustic patterns traced');
    const closeCaustics = JSON.parse(await evaluate(`(() => {
      const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, out = {};
      anax3d.setAerial(false);
      anax3d.setWater('caustic');
      for (const tier of ['layers', 'fine', 'procedural']) {
        anax3d.setCaustics(tier);
        anax3d.bench(1);
        const b = new Uint8Array(w * h * 4);
        gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b);
        let lit = 0, patterned = 0;
        for (let o = 0; o < b.length; o += 4) if (b[o + 1] === 255) { lit++; if (Math.abs(b[o] - 64) > 6) patterned++; }
        out[tier] = {lit, patterned};
      }
      anax3d.setCaustics('auto');
      anax3d.setWater(true);
      anax3d.setAerial(true);
      return JSON.stringify(out);
    })()`));
    console.log(`[3d] caustics close over the lit bed: ${JSON.stringify(closeCaustics)}`);
    for (const [tier, c] of Object.entries(closeCaustics)) {
      assert.ok(c.lit > 10000 && c.patterned > c.lit / 10, `${tier}: close over the lit bed the caustics pattern it: ${JSON.stringify(closeCaustics)}`);
    }
    // Water deeper than 64 m (ADR 0076 amended 2026-12-21): region 1000's bed at 10 m under water at 255 m, with a block standing on it to 30 m. The tile that
    // states its depth range (320 m here, so that slanted paths past 245 m read too) shows the bed at its own depth and the block, 225 m down, from the structure field: the path in the water of every
    // compared pixel (the 'terms' diagnostic's red, over the range) is the JS reference's. The same tile without a stated range, as the renderer wrote
    // it before, holds a saturated code that says only "64 m or deeper": it is drawn as with refraction off, with no floor at 64 m.
    {
      const deepLooks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 4, void: 0, sky: waterGolden.sky, looks: [defaultLook],
        regions: [{x: 1000, y: 1000, floor: 10 * 256, water: 255 * 256, cells: [0, 4096]}, {x: 1001, y: 1000, floor: 40 * 256, water: 20 * 256, cells: [0, 4096]}]}));
      const deepLookName = `environment-${createHash('sha256').update(deepLooks).digest('hex').slice(0, 16)}.json`;
      await writeFile(join(folder, deepLookName), deepLooks);
      const standing = box({east: [110, 150], north: [70, 110], z: [10, 30], color: [0.9, 0.2, 0.7]});
      const standingName = `1-1000-1000-structure-${createHash('sha256').update(standing).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, standingName), standing);
      const openDeep = async depthRange => {
        const bytes = waterTile({bed: bedPattern, baked: [0, 0, 255], bedHeight: 10, waterHeight: 255, depthCode: depthRange ? Math.round(255 * Math.sqrt(245 / depthRange)) : 255,
          lit: 255, pane: [5, 30, 50], depthRange});
        const name = `1-1000-1000-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, name), bytes);
        const index = JSON.parse(JSON.stringify(waterIndex));
        const node = index.root.children[0];
        delete node.content;
        node.contents = [{uri: name}, {uri: standingName}];
        node.boundingVolume = {box: [128, 128, 128, 128, 0, 0, 0, 128, 0, 0, 0, 128]};
        index.root.boundingVolume.box = [...index.root.boundingVolume.box.slice(0, 2), 128, ...index.root.boundingVolume.box.slice(3, 11), 128];
        index.root.extras = {anaximander: {environment: deepLookName, waterNormal: normalName}};
        await writeIndex(index);
        await goto(base + '/3d?reload=600&caustics=off&reflections=off&camera=1000,1000,128,40,330,0,75', "document.body?.dataset.preset === 'custom'");
        await until(async () => await field('allTilesLoaded') === 'true', 'the deep water loaded');
        await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === normalName && state; }, 'the deep water drawn by the pass');
      };
      await openDeep(320);
      const deep = JSON.parse(await evaluate(`(async () => {
        const [water, aerial, {waterRay}] = await Promise.all([import('/view3d-water.js'), import('/view3d-aerial.js'), import('/view3d-water-ray.js')]);
        const look = aerial.parseLookFile(await (await fetch('/3d/${deepLookName}')).json()).looks[0];
        const {renderer, camera} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, data = new Uint8Array(w * h * 4);
        anax3d.setAerial(false);
        anax3d.setWater('terms');
        anax3d.bench(2);
        gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, data);
        const field = anax3d.readStructureField(255);
        anax3d.setWater(true);
        anax3d.setAerial(true);
        camera.updateMatrixWorld();
        const shift = anax3d.gridToWorld(0, 0, 0), m = camera.matrixWorld.elements, eye = [m[12] - shift.x, m[13] - shift.y, m[14] - shift.z];
        const unit = a => { const l = Math.hypot(...a); return a.map(c => c / l); };
        const right = unit([m[0], m[1], m[2]]), up = unit([m[4], m[5], m[6]]), forward = unit([-m[8], -m[9], -m[10]]);
        const tanY = Math.tan(camera.fov * Math.PI / 360), tanX = tanY * camera.aspect, wave = [${tilted.join(', ')}].map(c => c / 255 * 2 - 1);
        const normal = water.refractionNormal(wave, wave, wave, look.water);
        const bed = {x0: 256000, y0: 256000, size: 256, range: 320, heightAt: () => 255 - water.bedDepth(Math.round(255 * Math.sqrt(245 / 320)) / 255, 320)};
        const out = {bed: {n: 0, worst: 0}, structure: {n: 0, worst: 0}, box: field?.box ?? null, floor: field?.floor ?? null};
        for (let j = 0; j < 40; j++) for (let i = 0; i < 40; i++) {
          const px = Math.round((i + 0.5) / 40 * (w - 1)), py = Math.round((j + 0.5) / 40 * (h - 1));
          const x = (2 * (px + 0.5) / w - 1) * tanX, y = (2 * (py + 0.5) / h - 1) * tanY, view = unit([0, 1, 2].map(k => right[k] * x + up[k] * y + forward[k]));
          if (!(view[2] < 0)) continue;
          const distance = (255 - eye[2]) / view[2], p = [0, 1].map(k => eye[k] + view[k] * distance);
          if (p.some(c => c < 256001 || c > 256255)) continue;
          const follow = from => waterRay({view, distance, forward, normal, pane: false, sceneZ: Infinity, eye: from, top: 255},
            {sceneAlong: () => Infinity, bed, field, waterIn: () => 255, regionAt: () => true, exitNormal: () => normal});
          const r = follow(eye);
          if (r.ends !== 'bed' && r.ends !== 'structure') continue;
          // A pixel beside the block's outline may take either side in single precision.
          const near = [[0.4, 0], [-0.4, 0], [0, 0.4], [0, -0.4]].some(([a, b]) => follow([eye[0] + a, eye[1] + b, eye[2]]).ends !== r.ends);
          if (near) continue;
          const drawn = data[(py * w + px) * 4] / 255 * 320, k = out[r.ends], d = Math.abs(drawn - Math.min(r.path, 320));
          k.n++;
          if (d > k.worst) { k.worst = d; k.at = {drawn, expected: r.path, px, py}; }
          k.least = Math.min(k.least ?? Infinity, drawn);
          k.most = Math.max(k.most ?? 0, drawn);
        }
        return JSON.stringify(out);
      })()`));
      console.log(`[3d] water 245 m deep: ${JSON.stringify(deep)}`);
      assert.ok(deep.bed.n > 200 && deep.bed.worst < 1.5 && deep.bed.least > 240 && deep.bed.most < 319, `the bed 245 m down is drawn at its depth, not at 64 m: ${JSON.stringify(deep)}`);
      assert.ok(deep.structure.n > 5 && deep.structure.worst < 2, `the block on the deep bed is found by the structure field: ${JSON.stringify(deep)}`);
      assert.ok(Math.abs(deep.floor - (255 - 320 - 16)) < 0.2, `the field reaches the deepest bed and its margin: ${JSON.stringify(deep)}`);
      await openDeep(null);
      const old = JSON.parse(await evaluate(`(() => {
        const {renderer} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const grab = () => { anax3d.bench(2); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        anax3d.setAerial(false);
        const out = {};
        for (const mode of ['terms', true]) {
          anax3d.setWater(mode);
          anax3d.setRefraction(true);
          const on = grab();
          anax3d.setRefraction(false);
          const off = grab();
          let worst = 0, changed = 0;
          for (let o = 0; o < on.length; o += 4) { const d = Math.max(...[0, 1, 2].map(k => Math.abs(on[o + k] - off[o + k]))); worst = Math.max(worst, d); if (d > 1) changed++; }
          out[String(mode)] = {worst, changed};
        }
        anax3d.setRefraction(true);
        anax3d.setAerial(true);
        return JSON.stringify(out);
      })()`));
      console.log(`[3d] the same water without a stated range: ${JSON.stringify(old)}`);
      for (const [mode, r] of Object.entries(old)) assert.equal(r.changed, 0, `without a stated range the saturated bed shows the unbent ray (${mode}): ${JSON.stringify(old)}`);
    }
    // What the water plane cuts (ADR 0076 amended 2026-12-22). One region mesh holds solids that break the surface and, far below, an open piece (a lone
    // face looking down) and an inside-out box: the owner's Lantern Deep, whose platform at the surface made every such piece in the region's one mesh a
    // pole up to the water. The plane cuts only what goes on through it at that texel: a post, one that runs up into its deck and one the ground
    // cuts (some of its underside left, open below that: a column to the field's floor) are whole, a slab flush with the water too; the pieces stand at their own heights, also under a closed box that hangs
    // clear over the water. The post the ground cuts has open water between its underside left and the face in it, half a metre of it: in the shallow water
    // two solids, the lower one open down to the field's floor; in the deep, where the field looks for water every sixteenth of 245 m, one down to it. In water 10 m deep and 245 m deep, in both squares of the field and in the drawn pixels: what the mesh changes in the path
    // through the water ('terms') is what the bent rays of those pixels meet, piece by piece, and next to nothing beside them.
    {
      const flat = png(4, 4, () => [128, 128, 255, 255]);
      const flatName = `water-normal-${createHash('sha256').update(flat).digest('hex').slice(0, 16)}.png`;
      await writeFile(join(folder, flatName), flat);
      const cases = [{name: '10 m deep', water: 20, range: null, low: 12, north: 106, camera: '125,92,42,0,45'}, {name: '245 m deep', water: 255, range: 250, low: 60, north: 170, camera: '118,88,290,0,45'}];
      for (const {name, water, range, low, north: far, camera} of cases) {
        const looks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 4, void: 0, sky: waterGolden.sky, looks: [defaultLook],
          regions: [{x: 1000, y: 1000, floor: 10 * 256, water: water * 256, cells: [0, 4096]}, {x: 1001, y: 1000, floor: 40 * 256, water: 20 * 256, cells: [0, 4096]}]}));
        const looksName = `environment-${createHash('sha256').update(looks).digest('hex').slice(0, 16)}.json`;
        await writeFile(join(folder, looksName), looks);
        const wide = water > 100 ? 8 : 3, at = (east, north, size = wide) => ({east: [east, east + size], north: [north, north + size]});
        // `held`: the column the field holds under the plane, [bottom, top] (the plane's height where it cuts the piece); `low` a second solid's under it.
        const list = [
          {what: 'a post', ...at(100, 124, 2), z: [9.5, water + 3], held: [9.5, water]},
          {what: 'a post in its deck', ...at(110, 124, 2), z: [9.5, water + 2.5], held: [9.5, water]},
          {what: 'a post the ground cuts', ...at(126, 126, 2), z: [9.5, water + 3], only: ['top', 'south', 'east', 'north', 'west'], ...(range ? {held: [water - range - 16, water]} : {held: [11, water], low: [water - 80, 10.5]})},
          {what: 'what is left of its underside', ...at(126, 126, 2), z: [11, 11.5], only: ['bottom'], held: null},
          {what: 'a face the ground left in it', ...at(126, 126, 2), z: [10, 10.5], only: ['top'], held: null},
          {what: 'its deck', east: [108, 114], north: [122, 128], z: [water + 2, water + 2.8], held: null},
          {what: 'a slab flush with the water', ...at(118, 124), z: [water - 1, water], held: [water - 1, water]},
          {what: 'an open piece', ...at(100, far), z: [low, low + 1], only: ['bottom'], held: [low, low]},
          {what: 'an inside-out box', ...at(112, far), z: [low, low + 1], inward: true, held: [low, low + 1]},
          {what: 'an inside-out box under a box in the air', ...at(124, far), z: [low, low + 1], inward: true, held: [low, low + 1]},
          {what: 'the box in the air', east: [123, 125 + wide], north: [far - 1, far + 1 + wide], z: [water + 1, water + 1.5], held: null},
        ];
        const bytes = pieces(list.map(piece => ({...piece, color: magenta})));
        const mesh = `1-1000-1000-structure-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, mesh), bytes);
        const ground = waterTile({bed: bedPattern, baked: [0, 0, 255], bedHeight: 10, waterHeight: water, depthCode: range ? Math.round(255 * Math.sqrt((water - 10) / range)) : DEPTH_CODE,
          lit: 255, depthRange: range});
        const groundName = `1-1000-1000-${createHash('sha256').update(ground).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, groundName), ground);
        const index = JSON.parse(JSON.stringify(waterIndex)), node = index.root.children[0];
        delete node.content;
        node.contents = [{uri: groundName}, {uri: mesh}];
        node.boundingVolume = {box: [128, 128, 135, 128, 0, 0, 0, 128, 0, 0, 0, 135]};
        index.root.boundingVolume.box = [...index.root.boundingVolume.box.slice(0, 2), 135, ...index.root.boundingVolume.box.slice(3, 11), 135];
        index.root.extras = {anaximander: {environment: looksName, waterNormal: flatName}};
        await writeIndex(index);
        await goto(base + `/3d?reload=600&caustics=off&reflections=off&camera=1000,1000,${camera}`, "document.body?.dataset.preset === 'custom'");
        await until(async () => await field('allTilesLoaded') === 'true', `the pieces in water ${name} loaded`);
        await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === flatName && state; }, `the water ${name} drawn by the pass`);
        await until(async () => { const r = await evaluate('anax3d.refraction'); return r.structures >= 1 && r.fields.some(f => f.height === water) && r; }, `the structure field of the water ${name}`);
        const cut = JSON.parse(await evaluate(`(() => {
          const list = ${JSON.stringify(list)}, plane = ${water}, range = ${range ?? 64}, floor = ${water} - 10;
          const {renderer, scene, camera, THREE} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
          anax3d.bench(1);
          const f = anax3d.readStructureField(plane), columns = {};
          // The field's column at each piece's middle, in every square that holds it.
          for (const p of list) {
            const x = 256000 + (p.east[0] + p.east[1]) / 2 + 0.01, y = 256000 + (p.north[0] + p.north[1]) / 2 + 0.01;
            columns[p.what] = f.levels.map((l, level) => { const i = Math.floor((x - l.x0) / l.texel), j = Math.floor((y - l.y0) / l.texel);
              return i >= 0 && j >= 0 && i < l.n && j < l.n ? [f.bottom(level, i, j), f.top(level, i, j), ...(p.low ? [f.bottom(level, i, j, 1), f.top(level, i, j, 1)] : [])].map(v => (Number.isFinite(v) ? Math.round(v * 100) / 100 : null)) : 'outside'; });
          }
          const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
          const mine = [];
          scene.traverse(m => { if (m.isMesh && m.userData.anaxStructure) mine.push(m); });
          anax3d.setAerial(false);
          anax3d.setWater('terms');
          const shown = grab();
          for (const m of mine) m.visible = false;
          const hidden = grab();
          for (const m of mine) m.visible = true;
          anax3d.setWater(true);
          anax3d.setAerial(true);
          const o = anax3d.gridToWorld(0, 0, 0), eye = [camera.position.x - o.x, camera.position.y - o.y, camera.position.z - o.z];
          // Whether the ray from p along d meets the box within s1 metres, grown by grow metres on every side.
          const meets = (p, d, box, z0, z1, s1, grow = 0) => { let a = 0, b = s1;
            const l = [256000 + box.east[0] - grow, 256000 + box.north[0] - grow, z0 - grow], u = [256000 + box.east[1] + grow, 256000 + box.north[1] + grow, z1 + grow];
            for (let k = 0; k < 3; k++) { if (d[k] === 0) { if (p[k] < l[k] || p[k] > u[k]) return false; continue; }
              const t1 = (l[k] - p[k]) / d[k], t2 = (u[k] - p[k]) / d[k]; a = Math.max(a, Math.min(t1, t2)); b = Math.min(b, Math.max(t1, t2)); } return a <= b; };
          const eta = 1 / 1.333, v3 = new THREE.Vector3(), rim = ${water > 100 ? 1.2 : 0.3}; // IOR of view3d-water.js
          const pieces = Object.fromEntries(list.filter(p => p.held).map(p => [p.what, {expected: 0, drawn: 0}]));
          let beside = 0, water = 0;
          for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
            const a = 4 * (j * w + i);
            v3.set((i + 0.5) / w * 2 - 1, (j + 0.5) / h * 2 - 1, 0.5).unproject(camera).sub(camera.position).normalize();
            const v = [v3.x, v3.y, v3.z];
            if (!(v[2] < 0)) continue;
            const s = (plane - eye[2]) / v[2], p = [eye[0] + v[0] * s, eye[1] + v[1] * s, plane];
            if (p[0] < 256000 || p[0] > 256256 || p[1] < 256000 || p[1] > 256256 || list.some(b => b.z[1] > plane && meets(eye, v, b, Math.max(b.z[0], plane), b.z[1], s, 0.1))) continue;
            water++;
            const c = -v[2], t = [eta * v[0], eta * v[1], eta * v[2] + eta * c - Math.sqrt(1 - eta * eta * (1 - c * c))], s1 = -floor / t[2];
            const changed = Math.abs(shown[a] - hidden[a]) > 1, hits = list.filter(b => b.held && meets(p, t, b, b.held[0], b.held[1], s1 - 0.5));
            if (hits.length === 1) { const r = pieces[hits[0].what]; r.expected++; if (changed) r.drawn++; }
            else if (!hits.length && changed && !list.some(b => b.held && meets(p, t, b, b.held[0], b.held[1], s1, rim))) beside++;
          }
          return JSON.stringify({texels: f.levels.map(l => l.texel), columns, pieces, beside, water});
        })()`));
        console.log(`[3d] what the plane cuts in water ${name}: ${JSON.stringify(cut)}`);
        const step = water > 100 ? 0.13 : 0.02;
        assert.equal(cut.texels.length, 2, `the field has its near and its far square: ${JSON.stringify(cut)}`);
        for (const {what, held, low = []} of list.filter(piece => piece.held)) for (const column of cut.columns[what]) {
          assert.ok(column !== 'outside' && column.every((v, k) => v !== null && Math.abs(v - [...held, ...low][k]) <= step), `water ${name}: the field holds ${what} from ${held[0]} to ${held[1]} m: ${JSON.stringify(cut)}`);
        }
        for (const [what, r] of Object.entries(cut.pieces)) assert.ok(r.expected > 40 && r.drawn >= 0.9 * r.expected, `water ${name}: ${what} is whole through the water: ${JSON.stringify(cut)}`);
        assert.ok(cut.beside <= 0.0005 * cut.water, `water ${name}: no pole stands over a piece: ${JSON.stringify(cut)}`);
      }
    }
    // Two solids a texel (ADR 0076 amended 2026-12-22). In one region mesh a small yellow box floats over a bigger red one, and three blue boxes hang one over
    // another (a third solid, joined with its neighbour in the field and told apart by the opaque depth), in water 10 m and 245 m deep, seen from 45 degrees
    // and straight down. Every pixel whose bent ray meets a box or the bed shows it at that distance ('terms'), the rays through the water between the boxes
    // above all: a field of one solid a texel drew a streak from each box down to the next there. No pixel of that water is
    // yellow. A tenth of the third solid's may be wrong: what the box over it hides from the eye the opaque depth cannot tell. Pixels
    // within a rim of an outline are left out (the field's texels).
    {
      const flat = png(4, 4, () => [128, 128, 255, 255]);
      const flatName = `water-normal-${createHash('sha256').update(flat).digest('hex').slice(0, 16)}.png`;
      await writeFile(join(folder, flatName), flat);
      const yellow = [0.95, 0.9, 0.05], red = [0.8, 0.05, 0.05], blue = [0.1, 0.2, 0.9], square = (east, north, half) => ({east: [east - half, east + half], north: [north - half, north + half]});
      const cases = [
        {name: '10 m deep', water: 20, range: null, rim: 0.12, slack: 0.6, cameras: {'45 degrees': '128,93,32,0,45', 'straight down': '127,102,36,0,90'},
          list: [{what: 'yellow', ...square(125, 105, 1), z: [18, 19], color: yellow}, {what: 'red', ...square(125, 105, 4), z: [11, 12.5], color: red},
            ...[[18.2, 19], [15, 15.8], [11, 12]].map(z => ({what: 'blue', ...square(133, 105, 1.5), z, color: blue}))]},
        {name: '245 m deep', water: 255, range: 320, rim: 0.8, slack: 3, cameras: {'45 degrees': '138,30,300,0,45', 'straight down': '140,66,330,0,90'},
          list: [{what: 'yellow', ...square(120, 80, 4), z: [240, 246], color: yellow}, {what: 'red', ...square(120, 80, 20), z: [20, 30], color: red},
            ...[[244, 250], [150, 156], [30, 40]].map(z => ({what: 'blue', ...square(165, 80, 6), z, color: blue}))]}];
      for (const {name, water, range, rim, slack, cameras, list} of cases) {
        const looks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 4, void: 0, sky: waterGolden.sky, looks: [defaultLook],
          regions: [{x: 1000, y: 1000, floor: 10 * 256, water: water * 256, cells: [0, 4096]}, {x: 1001, y: 1000, floor: 40 * 256, water: 20 * 256, cells: [0, 4096]}]}));
        const looksName = `environment-${createHash('sha256').update(looks).digest('hex').slice(0, 16)}.json`;
        await writeFile(join(folder, looksName), looks);
        const bytes = pieces(list), mesh = `1-1000-1000-structure-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, mesh), bytes);
        const code = range ? Math.round(255 * Math.sqrt((water - 10) / range)) : DEPTH_CODE, floor = water - (range ?? 64) * (code / 255) ** 2;
        const ground = waterTile({bed: bedPattern, baked: [0, 0, 255], bedHeight: 10, waterHeight: water, depthCode: code, lit: 255, depthRange: range});
        const groundName = `1-1000-1000-${createHash('sha256').update(ground).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, groundName), ground);
        const index = JSON.parse(JSON.stringify(waterIndex)), node = index.root.children[0];
        delete node.content;
        node.contents = [{uri: groundName}, {uri: mesh}];
        node.boundingVolume = {box: [128, 128, 135, 128, 0, 0, 0, 128, 0, 0, 0, 135]};
        index.root.boundingVolume.box = [...index.root.boundingVolume.box.slice(0, 2), 135, ...index.root.boundingVolume.box.slice(3, 11), 135];
        index.root.extras = {anaximander: {environment: looksName, waterNormal: flatName}};
        await writeIndex(index);
        for (const [from, camera] of Object.entries(cameras)) {
          await goto(base + `/3d?reload=600&caustics=off&reflections=off&camera=1000,1000,${camera}`, "document.body?.dataset.preset === 'custom'");
          await until(async () => await field('allTilesLoaded') === 'true', `the boxes in water ${name} from ${from} loaded`);
          await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === flatName && state; }, `the water ${name} drawn by the pass`);
          await until(async () => { const r = await evaluate('anax3d.refraction'); return r.structures >= 1 && r.fields.some(f => f.height === water) && r; }, `the boxes' field in the water ${name}`);
          const seen = JSON.parse(await evaluate(`(() => {
            const list = ${JSON.stringify(list)}, plane = ${water}, range = ${range ?? 64}, floor = ${floor}, rim = ${rim}, slack = ${slack};
            const {renderer, camera, THREE} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
            const grab = mode => { anax3d.setWater(mode); anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
            anax3d.setAerial(false);
            const terms = grab('terms'), shown = grab(true);
            anax3d.setAerial(true);
            // The field at the middle of the yellow box: both solids, each with its own colour.
            const f = anax3d.readStructureField(plane), x = 256000 + (list[0].east[0] + list[0].east[1]) / 2 + 0.01, y = 256000 + (list[0].north[0] + list[0].north[1]) / 2 + 0.01;
            const held = f.levels.map((l, level) => { const i = Math.floor((x - l.x0) / l.texel), j = Math.floor((y - l.y0) / l.texel);
              return i >= 0 && j >= 0 && i < l.n && j < l.n ? [0, 1].map(layer => [f.bottom(level, i, j, layer), f.top(level, i, j, layer), ...f.colour(level, i, j, layer)].map(v => (Number.isFinite(v) ? v : null))) : 'outside'; });
            const o = anax3d.gridToWorld(0, 0, 0), eye = [camera.position.x - o.x, camera.position.y - o.y, camera.position.z - o.z];
            // Where the ray from p along d enters a box grown by grow metres (from z0 to z1), or Infinity.
            const enters = (p, d, b, z0, z1, grow) => { let a = 0, e = Infinity;
              const lo = [256000 + b.east[0] - grow, 256000 + b.north[0] - grow, z0 - grow], hi = [256000 + b.east[1] + grow, 256000 + b.north[1] + grow, z1 + grow];
              for (let k = 0; k < 3; k++) { if (d[k] === 0) { if (p[k] < lo[k] || p[k] > hi[k]) return Infinity; continue; }
                const t1 = (lo[k] - p[k]) / d[k], t2 = (hi[k] - p[k]) / d[k]; a = Math.max(a, Math.min(t1, t2)); e = Math.min(e, Math.max(t1, t2)); }
              return a <= e ? a : Infinity; };
            const eta = 1 / 1.333, v3 = new THREE.Vector3(), kinds = ['yellow', 'red', 'blue', 'bed'], sums = {}; // IOR of view3d-water.js
            for (const kind of kinds) for (const gap of ['', ' through the water between']) sums[kind + gap] = {n: 0, right: 0, colour: [0, 0, 0]};
            const between = []; // the pixels whose ray passes under the yellow box and over the red one's bottom within its outline
            for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
              const a = 4 * (j * w + i);
              v3.set((i + 0.5) / w * 2 - 1, (j + 0.5) / h * 2 - 1, 0.5).unproject(camera).sub(camera.position).normalize();
              const v = [v3.x, v3.y, v3.z];
              if (!(v[2] < 0)) continue;
              const s = (plane - eye[2]) / v[2], p = [eye[0] + v[0] * s, eye[1] + v[1] * s, plane];
              if (p[0] < 256001 || p[0] > 256255 || p[1] < 256001 || p[1] > 256255) continue;
              const c = -v[2], t = [eta * v[0], eta * v[1], eta * v[2] + eta * c - Math.sqrt(1 - eta * eta * (1 - c * c))], bed = (floor - plane) / t[2];
              const end = [0, 1].map(k => p[k] + t[k] * bed);
              if (end.some(q => q < 256001 || q > 256255)) continue;
              const first = grow => list.reduce((best, b, k) => { const e = enters(p, t, b, b.z[0], b.z[1], grow); return e < best[0] ? [e, k] : best; }, [bed, -1]);
              const at = first(0);
              if (first(rim)[1] !== at[1] || first(-rim)[1] !== at[1]) continue;
              const small = list[0], under = [[small, list[1]], [list[2], list[3]], [list[3], list[4]]]
                .some(([upper, lower]) => { const e = enters(p, t, upper, lower.z[1], upper.z[0], -rim); return e < at[0]; });
              const kind = at[1] < 0 ? 'bed' : list[at[1]].what, r = sums[kind + (under ? ' through the water between' : '')];
              r.n++;
              // The opaque depth takes a point for the thing drawn there within 3 % of its distance (soundAt), so a third solid may be met that much early.
              const off = Math.abs(terms[a] / 255 * range - Math.min(at[0], range)), more = kind === 'blue' ? 0.03 * (s + at[0]) / -t[2] : 0;
              r.worst = Math.max(r.worst ?? 0, off);
              if (off <= slack + more) r.right++;
              for (let k = 0; k < 3; k++) r.colour[k] += shown[a + k];
              if (enters(p, t, small, list[1].z[1], small.z[0], -rim) < at[0]) between.push([a, kind]);
            }
            const mean = r => r.colour.map(c => c / Math.max(r.n, 1)), yellow = mean(sums.yellow), red = mean(sums.red), bedMean = mean(sums.bed);
            const far = (q, m) => Math.hypot(...[0, 1, 2].map(k => shown[q + k] - m[k]));
            // A pixel of the water between is yellow where it is nearer that box's mean colour than that of what its ray meets.
            const yellows = between.filter(([a, kind]) => far(a, yellow) < far(a, kind === 'red' ? red : bedMean)).length;
            return JSON.stringify({solids: anax3d.refraction.solids, held, sums: Object.fromEntries(Object.entries(sums).map(([k, r]) => [k, {n: r.n, right: r.right, worst: Math.round((r.worst ?? 0) * 100) / 100}])), yellow, red, bedMean, between: between.length, yellows});
          })()`));
          console.log(`[3d] boxes over boxes in water ${name}, ${from}: ${JSON.stringify(seen)}`);
          const step = water > 100 ? 0.13 : 0.02, brief = `water ${name}, ${from}: ${JSON.stringify(seen)}`;
          assert.equal(seen.solids, 2);
          assert.ok(seen.held.some(h => h !== 'outside'), brief);
          for (const h of seen.held) if (h !== 'outside') for (const [layer, b] of [list[0], list[1]].entries()) {
            assert.ok(Math.abs(h[layer][0] - b.z[0]) <= step && Math.abs(h[layer][1] - b.z[1]) <= step && b.color.every((c, k) => Math.abs(h[layer][2 + k] - c) < 0.02),
              `the field holds both boxes, each with its colour: ${brief}`);
          }
          assert.ok(seen.sums.yellow.n > 200 && seen.sums.red.n > 200 && seen.sums.blue.n > 200 && seen.between > 200, `the view shows the boxes and the water between them: ${brief}`);
          for (const [what, r] of Object.entries(seen.sums)) assert.ok(r.right >= (what.startsWith('blue') ? 0.9 : 0.98) * r.n, `${what} is drawn where its bent ray meets it, with no streak: ${brief}`);
          assert.equal(seen.yellows, 0, `no yellow in the water between the boxes: ${brief}`);
        }
      }
    }
    // ADR 0094: what a tile keeps on the card is smaller and what is drawn is the same, byte for byte. The rippled water tile with its three properties in one
    // RGBA picture (as before) and with the depth in one picture and the shares in another, or a share stated for the whole tile; beside it a submerged box
    // whose atlas page and sun page are whole or stored as their upper half. Straight down, and with both shares from low and from far (the pages' mip levels),
    // the frames of each pair are equal: the water, its terms (depth and lit share), its caustic diagnostic (the sun share) and the water with every caustic drawn.
    {
      const box = {east: [60, 100], north: [110, 150], z: [11, 24], sun: 255};
      const tileOf = (lit, sun, depthCode, packed) => waterTile({bed: bedPattern, baked: [0, 0, 255], bedHeight: 10, waterHeight: 20, depthCode, lit, sun, pane: [5, 30, 50], packed});
      const cases = {
        'both shares vary': [x => [255, 200, 90, 0][x], x => [255, 31, 180, 0][x], x => [101, 99, 104, 90][x]],
        'lit everywhere': [255, x => [255, 31, 180, 0][x], 101],
        'both stated': [255, 0, 101],
      };
      const PAIR_FRAMES = `(async () => {
        const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, out = {};
        const hash = async () => {
          anax3d.bench(1);
          const b = new Uint8Array(w * h * 4);
          gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b);
          return [...new Uint8Array(await crypto.subtle.digest('SHA-256', b))].map(x => x.toString(16).padStart(2, '0')).join('');
        };
        anax3d.setCaustics('layers');
        for (const mode of [true, 'terms', 'caustic']) { anax3d.setWater(mode); out['water ' + mode] = await hash(); }
        anax3d.setWater(true);
        return JSON.stringify({out, bytes: anax3d.stats.tileBytes});
      })()`;
      const saved = {};
      for (const [name, [lit, sun, depthCode]] of Object.entries(cases)) {
        const drawn = {};
        for (const before of [true, false]) {
          const contents = [];
          for (const [part, bytes] of [['', tileOf(lit, sun, depthCode, before)], ['-structure', sunBox({...box, page: before ? 128 : 64})]]) {
            const file = `1-1000-1000${part}-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
            await writeFile(join(folder, file), bytes);
            contents.push({uri: file});
          }
          const index = JSON.parse(JSON.stringify({...waterIndex, root: {...waterIndex.root, extras: {anaximander: {environment: waterLookName, waterNormal: rippledName}}}}));
          const node = index.root.children[0];
          node.contents = contents;
          delete node.content;
          node.boundingVolume = {box: [128, 128, 30, 128, 0, 0, 0, 128, 0, 0, 0, 30]};
          await writeIndex(index);
          for (const camera of ['1000,1000,80,128,60,0,90', ...(name === 'both shares vary' ? ['1000,1000,110,60,45,20,18', '1000,1000,128,-300,900,0,40'] : [])]) {
            await goto(base + `/3d?reload=600&reflections=off&bounds=off&labels=off&camera=${camera}`, "document.body?.dataset.preset === 'custom'");
            await until(async () => await field('allTilesLoaded') === 'true', `the ${name} pair's view loaded`);
            await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === rippledName && state; }, `the ${name} pair's water`);
            await until(async () => (await evaluate('anax3d.caustics')).layer, `the ${name} pair's caustic patterns traced`);
            const frames = JSON.parse(await evaluate(PAIR_FRAMES));
            assert.equal(new Set(Object.values(frames.out)).size, 3, `the three pictures differ from each other (${name}): ${JSON.stringify(frames)}`);
            if (before) drawn[camera] = frames;
            else {
              assert.deepEqual(frames.out, drawn[camera].out, `${name}, ${camera}: the same frames from either layout`);
              saved[name] = drawn[camera].bytes - frames.bytes;
            }
          }
        }
      }
      // The box's pages: half of 128 x 128 texels at 4 bytes and at 1, with their mip levels. The properties: 4 x 4 texels, 1, 2 or 3 of their 4 bytes.
      const pages = 128 * 64 * 5 * 4 / 3;
      for (const [name, bytes] of [['both shares vary', 16], ['lit everywhere', 32], ['both stated', 48]]) assert.ok(Math.abs(saved[name] - pages - bytes) <= 2, `${name}: ${saved[name]} bytes less`);
      console.log(`[3d] smaller data textures (ADR 0094): the same frames, ${JSON.stringify(saved)} bytes less a tile`);
    }
    // ADR 0087: caustics on structures. In the rippled water tile (bed 10 m, water 20 m) stand four submerged textured contents
    // each with a sun page (the property texture the bake writes): a plate 4 m by 3 m with a sun share of 1 (its top 7.8 m under the surface) and one of 0
    // beside it, a wall 8 m wide and 9 m tall with a share of 1 (its top 1 m under the surface) and one of 0 beside it. From above the plates show their
    // tops and from the east at low angle the walls show their sides, each with refraction on (the tops through the structure field, the sides through
    // the opaque pass) and off (both through the opaque pass) and at each pinned tier: what a content shows (shown against hidden) changes with the tier
    // on the sun-lit plate and wall, on a good part of its pixels, and on the shaded ones in none. `?caustics=off` draws a content with a sun page as the
    // same content without one (no program change, no byte differs) and the contents without a page are not patched.
    {
      const rippledIndex = {...waterIndex, root: {...waterIndex.root, extras: {anaximander: {environment: waterLookName, waterNormal: rippledName}}}};
      const shapes = {
        plateSun: {east: [44, 47], north: [126, 130], z: [12, 12.2], sun: 255},
        plateShade: {east: [49, 52], north: [126, 130], z: [12, 12.4], sun: 0},
        wallSun: {east: [30, 30.2], north: [120, 128], z: [10, 19], sun: 255},
        wallShade: {east: [30, 30.2], north: [130, 138], z: [10, 18.5], sun: 0},
      };
      const indexWith = async sunny => {
        const index = JSON.parse(JSON.stringify(rippledIndex));
        const names = [];
        for (const shape of Object.values(shapes)) {
          const bytes = sunBox({...shape, sun: sunny ? shape.sun : null});
          const name = `1-1000-1000-structure-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
          await writeFile(join(folder, name), bytes);
          names.push(name);
        }
        const node = index.root.children[0];
        node.contents = [{uri: tileName}, ...names.map(uri => ({uri}))];
        delete node.content;
        node.boundingVolume = {box: [128, 128, 30, 128, 0, 0, 0, 128, 0, 0, 0, 30]};
        await writeIndex(index);
      };
      const view = {top: '1000,1000,48,128,28,0,90', wall: '1000,1000,44,129,24,270,25'};
      const open = async (key, extra = '') => {
        await goto(base + `/3d?reload=600&reflections=off&bounds=off&labels=off${extra}&camera=${view[key]}`, "document.body?.dataset.preset === 'custom'");
        await until(async () => await field('allTilesLoaded') === 'true', `the structure-caustics ${key} view loaded`);
        await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === rippledName && state; }, `the structure-caustics ${key} view: the rippled water`);
        await until(async () => { const r = await evaluate('anax3d.refraction'); return r.structures >= 4 && r.fields.length === 1 && r; }, `the structure-caustics ${key} view: the structure field`);
        await until(async () => (await evaluate('anax3d.caustics')).layer, `the structure-caustics ${key} view: the caustic patterns traced`);
      };
      const STRUCTURE_FRAMES = (refraction, tiers) => `(async () => {
        const {renderer, scene, THREE} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        const tops = ${JSON.stringify(Object.fromEntries(Object.entries(shapes).map(([k, s]) => [k, s.z[1]])))};
        const box3 = new THREE.Box3(), mine = {};
        scene.traverse(m => { if (m.isMesh && m.userData.anaxStructure) { const top = box3.setFromObject(m).max.z; for (const [k, z] of Object.entries(tops)) if (Math.abs(top - z) < 0.05) (mine[k] ??= []).push(m); } });
        anax3d.setAerial(false);
        anax3d.setRefraction(${refraction});
        anax3d.setCaustics(false);
        const off = grab(), again = grab();
        let unstable = 0;
        for (let k = 0; k < off.length; k++) if (off[k] !== again[k]) unstable++;
        const masks = {};
        for (const [key, list] of Object.entries(mine)) {
          for (const m of list) m.visible = false;
          const hidden = grab();
          for (const m of list) m.visible = true;
          const mask = new Uint8Array(w * h);
          for (let k = 0; k < w * h; k++) mask[k] = Math.max(Math.abs(off[4 * k] - hidden[4 * k]), Math.abs(off[4 * k + 1] - hidden[4 * k + 1]), Math.abs(off[4 * k + 2] - hidden[4 * k + 2])) > 6 ? 1 : 0;
          masks[key] = mask;
        }
        const out = {meshes: Object.fromEntries(Object.entries(mine).map(([k, l]) => [k, l.length])), unstable, tiers: {}};
        for (const tier of ${JSON.stringify(tiers)}) {
          anax3d.setCaustics(tier);
          const on = grab(), report = {};
          for (const [key, mask] of Object.entries(masks)) {
            let pixels = 0, changed = 0, strong = 0, most = 0;
            for (let k = 0; k < w * h; k++) {
              if (!mask[k]) continue;
              pixels++;
              const d = Math.max(Math.abs(on[4 * k] - off[4 * k]), Math.abs(on[4 * k + 1] - off[4 * k + 1]), Math.abs(on[4 * k + 2] - off[4 * k + 2]));
              if (d > 0) changed++;
              if (d > 2) strong++;
              if (d > most) most = d;
            }
            report[key] = {pixels, changed, strong, most};
          }
          out.tiers[tier] = report;
        }
        anax3d.setCaustics('auto');
        anax3d.setRefraction(true);
        anax3d.setAerial(true);
        return JSON.stringify(out);
      })()`;
      await indexWith(true);
      const results = {};
      for (const [key, shown] of [['top', ['plateSun', 'plateShade']], ['wall', ['wallSun', 'wallShade']]]) {
        await open(key);
        const patched = (await evaluate('anax3d.caustics')).structures;
        assert.ok(patched && patched.structures >= 4, `the four contents with a sun page have their materials patched: ${JSON.stringify(patched)}`);
        for (const refraction of [true, false]) {
          // Each tier set here is drawn at once, so this one call waits for the driver to compile the water's two largest programs three times (over 30 s).
          const r = JSON.parse(await evaluate(STRUCTURE_FRAMES(refraction, ['layers', 'fine', 'procedural']), 120000));
          results[`${key} refraction ${refraction}`] = r;
          assert.equal(r.unstable, 0, `the ${key} view draws the same frame twice (refraction ${refraction}): ${JSON.stringify(r)}`);
          for (const name of shown) assert.ok(r.meshes[name] >= 1, `the ${key} view finds ${name}: ${JSON.stringify(r)}`);
          for (const tier of ['layers', 'fine', 'procedural']) {
            const lit = r.tiers[tier][shown[0]], shaded = r.tiers[tier][shown[1]];
            const where = `${key} view, refraction ${refraction}, ${tier}: ${JSON.stringify(r.tiers[tier])}`;
            assert.ok(lit.pixels > 300 && shaded.pixels > 300, `the view shows both contents (${shown.join(', ')}): ${where}`);
            assert.ok(lit.changed >= 0.04 * lit.pixels && lit.strong >= 20, `the sun-lit ${shown[0]} carries the caustic on a good part of its pixels: ${where}`);
            assert.ok(shaded.changed <= 0.01 * shaded.pixels, `the shaded ${shown[1]} carries none: ${where}`);
          }
        }
      }
      console.log(`[3d] caustics on structures: ${JSON.stringify(results)}`);
      // `?caustics=off`: a content with a sun page is drawn as the same content without one, and the contents without are not patched.
      const HASH = `(async () => {
        const {renderer} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        anax3d.bench(1);
        const b = new Uint8Array(w * h * 4);
        gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b);
        return [...new Uint8Array(await crypto.subtle.digest('SHA-256', b))].map(x => x.toString(16).padStart(2, '0')).join('');
      })()`;
      const hashes = {};
      for (const sunny of [true, false]) {
        await indexWith(sunny);
        for (const key of ['top', 'wall']) {
          await open(key, '&caustics=off');
          const state = await evaluate('anax3d.caustics');
          assert.ok(!state.on && state.tier === 'off' && state.requested === 'off', `?caustics=off: ${JSON.stringify(state)}`);
          assert.equal(state.structures.structures, sunny ? 4 : 0, `${sunny ? 'with' : 'without'} sun pages: ${JSON.stringify(state.structures)}`);
          hashes[`${key} ${sunny}`] = await evaluate(HASH);
        }
      }
      for (const key of ['top', 'wall']) assert.equal(hashes[`${key} true`], hashes[`${key} false`], `?caustics=off: the ${key} view of the contents with sun pages is that of the contents without`);
      // The contents without a sun page are drawn as before at every tier (no gain: nothing is patched).
      await open('top');
      const plain = JSON.parse(await evaluate(STRUCTURE_FRAMES(true, ['layers'])));
      for (const name of ['plateSun', 'plateShade']) assert.equal(plain.tiers.layers[name].changed, 0, `without a sun page ${name} carries no caustic: ${JSON.stringify(plain.tiers.layers)}`);
    }
    await writeIndex(waterIndex);
    await goto(waterView, "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the water view loaded again');
    await until(async () => { const state = await evaluate('anax3d.water'); return state.normalMap === normalName && state.on && state.meshes === 2 && state; }, 'the one-normal map back');
    // About 108 m into region 1000 (water) and into region 1001 (land).
    const sampled = async (fraction, row = 0.5) => {
      const shot = await page.call('Page.captureScreenshot', {format: 'png'});
      return evaluate(`(async () => {
        const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob('${shot.data}'), c => c.charCodeAt(0))], {type: 'image/png'}));
        const canvas = new OffscreenCanvas(bitmap.width, bitmap.height), context = canvas.getContext('2d');
        context.drawImage(bitmap, 0, 0);
        const box = anax3d.renderer.domElement.getBoundingClientRect();
        return [...context.getImageData(Math.round(box.left + box.width * ${fraction}), Math.round(box.top + box.height * ${row}), 1, 1).data.slice(0, 3)];
      })()`);
    };
    const shaded = await sampled(0.42);
    assert.ok(!(shaded[2] > 200 && shaded[0] < 30) && shaded[0] > shaded[2], 'the pass shows the bed through the water, not the baked picture: ' + shaded);
    await evaluate('anax3d.setWater(false)');
    assert.deepEqual(await evaluate('[anax3d.water.on, anax3d.water.requested]'), [false, false]);
    let wet;
    await until(async () => { wet = await sampled(0.42); return wet[2] > 200 && wet[0] < 30; }, 'the baked water drawn blue with the pass off').catch(error => { throw new Error(`${error.message}: ${wet}`); });
    await evaluate('anax3d.setWater(true)');
    const dry = await sampled(0.58);
    assert.ok(dry[1] > dry[0] + 60 && dry[1] > dry[2] + 60, 'the land beside it is green: ' + dry);
    // A submerged structure seen through the water keeps its shape. The water tile's node gets a structure block (56 m square, 0 to 16 m,
    // standing through the bed at 10 m, its top 4 m under the water at 20 m) as a second content, seen from 40 m looking 45 degrees down. Its structure
    // field holds it (top 16 m, bottom 0, its colour; nothing in front of it), and its image through the water, found as what changes when the
    // structures are hidden, is whole: no more than a few connected pieces and no holes, at three camera places half a metre apart, the same size
    // within 15% (the earlier screen-space march broke a post into shards and a box's edges into streaks as the camera moved).
    {
      const shell = block(magenta, 16);
      const shellName = `1-1000-1000-structure-${createHash('sha256').update(shell).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, shellName), shell);
      const withBlock = JSON.parse(JSON.stringify(waterIndex));
      const node = withBlock.root.children[0];
      node.contents = [{uri: tileName}, {uri: shellName}];
      delete node.content;
      node.boundingVolume = {box: [128, 128, 30, 128, 0, 0, 0, 128, 0, 0, 0, 30]};
      await writeIndex(withBlock);
      await goto(base + '/3d?reload=600&reflections=off&bounds=off&labels=off&camera=1000,1000,128,60,40,0,45', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the submerged block view loaded');
      const fieldState = await until(async () => { const r = await evaluate('anax3d.refraction'); return r.structures > 0 && r.fields.length === 1 && r; },
        'the structure field drawn for the water plane');
      const held = JSON.parse(await evaluate(`(() => {
        const f = anax3d.readStructureField(anax3d.refraction.fields[0].height);
        const at = (x, y) => { for (let level = 0; level < f.levels.length; level++) { const l = f.levels[level], i = Math.floor((x - l.x0) / l.texel), j = Math.floor((y - l.y0) / l.texel);
          if (i >= 0 && j >= 0 && i < l.n && j < l.n) return {top: f.top(level, i, j), bottom: f.bottom(level, i, j), colour: f.colour(level, i, j), texel: l.texel}; } return null; };
        const inside = at(256128, 256128), outside = at(256128, 256090);
        return JSON.stringify({height: f.height, inside, outside: outside && {top: outside.top === -Infinity ? null : outside.top, texel: outside.texel}});
      })()`));
      assert.ok(Math.abs(held.height - 20) < 0.01 && Math.abs(held.inside.top - 16) < 0.05 && Math.abs(held.inside.bottom) < 0.05
        && held.inside.colour.every((c, k) => Math.abs(c - magenta[k]) < 0.02) && held.outside?.texel > 0 && held.outside.top === null,
        'the field holds the block under the plane, cut at it, and nothing beside it: ' + JSON.stringify({held, fields: fieldState.fields}));
      // One camera place an evaluation (each draws two frames under SwiftShader).
      const start = JSON.parse(await evaluate('JSON.stringify(anax3d.getView())')), pieces = [];
      for (const dx of [0, 0.5, 1]) pieces.push(JSON.parse(await evaluate(`(() => {
        const {renderer, scene} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        const structures = [];
        scene.traverse(m => { if (m.isMesh && m.userData.anaxStructure) structures.push(m); });
        anax3d.setView({x: ${start.x} + ${dx}});
        const shown = grab();
        for (const m of structures) m.visible = false;
        const hidden = grab();
        for (const m of structures) m.visible = true;
        // What the block changes: its own pixels above the water and its image through it.
        const mask = new Uint8Array(w * h);
        for (let k = 0; k < w * h; k++) { const a = 4 * k;
          mask[k] = Math.abs(shown[a] - hidden[a]) > 24 || Math.abs(shown[a + 1] - hidden[a + 1]) > 24 || Math.abs(shown[a + 2] - hidden[a + 2]) > 24 ? 1 : 0; }
        const label = new Int32Array(w * h).fill(-1);
        const flood = (k0, value, id) => { const stack = [k0]; label[k0] = id; let n = 0, edge = false;
          while (stack.length) { const k = stack.pop(); n++; const x = k % w, y = (k - x) / w; if (x === 0 || y === 0 || x === w - 1 || y === h - 1) edge = true;
            if (x > 0 && label[k - 1] < 0 && mask[k - 1] === value) { label[k - 1] = id; stack.push(k - 1); }
            if (x < w - 1 && label[k + 1] < 0 && mask[k + 1] === value) { label[k + 1] = id; stack.push(k + 1); }
            if (y > 0 && label[k - w] < 0 && mask[k - w] === value) { label[k - w] = id; stack.push(k - w); }
            if (y < h - 1 && label[k + w] < 0 && mask[k + w] === value) { label[k + w] = id; stack.push(k + w); } }
          return {n, edge}; };
        const parts = [], holes = [];
        for (let k = 0; k < w * h; k++) if (label[k] < 0) { const r = flood(k, mask[k], k); if (mask[k]) parts.push(r.n); else if (!r.edge) holes.push(r.n); }
        parts.sort((a, b) => b - a);
        return JSON.stringify({parts: parts.slice(0, 8), count: parts.length, holes});
      })()`)));
      await evaluate(`anax3d.setView({x: ${start.x}})`);
      assert.ok(pieces.every(p => p.parts[0] > 2000 && p.count <= 3 && p.holes.every(n => n <= 2)) &&
        pieces.every(p => Math.abs(p.parts[0] - pieces[0].parts[0]) < 0.15 * pieces[0].parts[0]),
        'the submerged block keeps its shape through the water, whole and steady as the camera moves: ' + JSON.stringify(pieces));
      await writeIndex(waterIndex);
    }
    // ADR 0076 amended: submerged structures refract whole. In the water tile (bed 10 m, water 20 m, a flat normal map, so the bend is
    // the flat surface's) stand a 6 m cube cut at the bed as the renderer cuts what lies under the terrain (no bottom face; its top 6.5 m under the
    // surface) and a slab 1 m thick straddling the surface (19.5 to 20.5 m), each its own content. Seen from above and from low angles, with refraction
    // on and off, what each changes (shown against hidden) is compared pixel by pixel with where the pixel's ray, bent at the flat surface (or straight
    // with refraction off), meets the box's part under the water before the bed: at least 90 % of those pixels show it and few others do, and the cube's
    // image is one piece with no holes. An earlier version drew the cube hollow (its field held the open box's top as a sheet: from below it saw the top's underside)
    // and lost half the slab's submerged sides (its 32 steps along the ray passed through the half metre under the surface).
    {
      const flatNormal = png(4, 4, () => [128, 128, 255, 255]);
      const flatNormalName = `water-normal-${createHash('sha256').update(flatNormal).digest('hex').slice(0, 16)}.png`;
      await writeFile(join(folder, flatNormalName), flatNormal);
      const shapes = {cube: {east: [120, 126], north: [120, 126], z: [10, 13.5], color: magenta, open: true},
        slab: {east: [100, 140], north: [80, 82], z: [19.5, 20.5], color: orange}};
      const names = {};
      for (const [key, shape] of Object.entries(shapes)) {
        const bytes = box(shape);
        names[key] = `1-1000-1000-structure-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, names[key]), bytes);
      }
      const withBoxes = JSON.parse(JSON.stringify(waterIndex));
      const node = withBoxes.root.children[0];
      node.contents = [{uri: tileName}, {uri: names.cube}, {uri: names.slab}];
      delete node.content;
      node.boundingVolume = {box: [128, 128, 30, 128, 0, 0, 0, 128, 0, 0, 0, 30]};
      withBoxes.root.extras = {anaximander: {environment: waterLookName, waterNormal: flatNormalName}};
      await writeIndex(withBoxes);
      // `top` names the shape's meshes (their top's height); `shape` its box (region metres); `on` refraction.
      const MEASURE = (shape, on) => `(() => {
        const {renderer, scene, camera, THREE} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        const box3 = new THREE.Box3(), mine = [];
        scene.traverse(m => { if (m.isMesh && m.userData.anaxStructure && Math.abs(box3.setFromObject(m).max.z - ${shape.z[1]}) < 0.05) mine.push(m); });
        anax3d.setRefraction(${on});
        anax3d.setAerial(false);
        const shown = grab();
        for (const m of mine) m.visible = false;
        const hidden = grab();
        for (const m of mine) m.visible = true;
        anax3d.setAerial(true);
        anax3d.setRefraction(true);
        // Grid metres: the world is the grid less the engine's origin.
        const o = anax3d.gridToWorld(0, 0, 0), eye = [camera.position.x - o.x, camera.position.y - o.y, camera.position.z - o.z];
        const lo = [256000 + ${shape.east[0]}, 256000 + ${shape.north[0]}], hi = [256000 + ${shape.east[1]}, 256000 + ${shape.north[1]}];
        const meets = (p, d, z0, z1, s1) => { let a = 0, b = s1; const l = [...lo, z0], u = [...hi, z1];
          for (let k = 0; k < 3; k++) { if (d[k] === 0) { if (p[k] < l[k] || p[k] > u[k]) return false; continue; }
            const t1 = (l[k] - p[k]) / d[k], t2 = (u[k] - p[k]) / d[k]; a = Math.max(a, Math.min(t1, t2)); b = Math.min(b, Math.max(t1, t2)); } return a <= b; };
        const eta = 1 / 1.333, v3 = new THREE.Vector3(); // IOR of view3d-water.js
        let expected = 0, both = 0, extra = 0, water = 0;
        const mask = new Uint8Array(w * h);
        for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
          const k = j * w + i, a = 4 * k;
          mask[k] = Math.max(Math.abs(shown[a] - hidden[a]), Math.abs(shown[a + 1] - hidden[a + 1]), Math.abs(shown[a + 2] - hidden[a + 2])) > 6 ? 1 : 0;
          v3.set((i + 0.5) / w * 2 - 1, (j + 0.5) / h * 2 - 1, 0.5).unproject(camera).sub(camera.position).normalize();
          const v = [v3.x, v3.y, v3.z];
          if (!(v[2] < 0)) continue;
          // The water's surface, unless the shape's part above it is met first.
          const s = (20 - eye[2]) / v[2], p = [eye[0] + v[0] * s, eye[1] + v[1] * s, 20];
          if (p[0] < 256000 || p[0] > 256256 || p[1] < 256000 || p[1] > 256256) continue;
          if (${shape.z[1]} > 20 && meets(eye, v, 20, ${shape.z[1]}, s)) continue;
          water++;
          // Snell's law at the flat surface (up), as the water's shader bends the ray.
          const c = -v[2], t = ${on} ? [eta * v[0], eta * v[1], eta * v[2] + eta * c - Math.sqrt(1 - eta * eta * (1 - c * c))] : v;
          const hit = meets(p, t, ${shape.z[0]}, Math.min(${shape.z[1]}, 20), (10 - 20) / t[2]);
          if (hit) { expected++; if (mask[k]) both++; } else if (mask[k]) extra++;
        }
        // The pieces and holes of what changed (as the check above).
        const label = new Int32Array(w * h).fill(-1);
        const flood = (k0, value) => { const stack = [k0]; label[k0] = 1; let n = 0, edge = false;
          while (stack.length) { const k = stack.pop(); n++; const x = k % w, y = (k - x) / w; if (x === 0 || y === 0 || x === w - 1 || y === h - 1) edge = true;
            for (const q of [x > 0 ? k - 1 : -1, x < w - 1 ? k + 1 : -1, y > 0 ? k - w : -1, y < h - 1 ? k + w : -1]) if (q >= 0 && label[q] < 0 && mask[q] === value) { label[q] = 1; stack.push(q); } }
          return {n, edge}; };
        const parts = [], holes = [];
        for (let k = 0; k < w * h; k++) if (label[k] < 0) { const r = flood(k, mask[k]); if (mask[k]) parts.push(r.n); else if (!r.edge) holes.push(r.n); }
        parts.sort((a, b) => b - a);
        return JSON.stringify({meshes: mine.length, water, expected, both, extra, parts: parts.slice(0, 4), count: parts.length, holes: holes.sort((a, b) => b - a).slice(0, 6)});
      })()`;
      const views = [['the cube from above', 'cube', '123,104,36,0,55'], ['the cube from 25 degrees', 'cube', '123,100,24,0,25'],
        ['the cube from 15 degrees', 'cube', '116,102,22.5,15,15'], ['the slab from the south', 'slab', '120,76,21.5,0,20'], ['the slab\'s end', 'slab', '145,81,21.5,270,20']];
      const seen = [];
      for (const [label, which, camera] of views) {
        await goto(base + `/3d?reload=600&reflections=off&bounds=off&labels=off&camera=1000,1000,${camera}`, "document.body?.dataset.preset === 'custom'");
        await until(async () => await field('allTilesLoaded') === 'true', `${label}: loaded`);
        await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === flatNormalName && state; }, `${label}: the water pass on`);
        await until(async () => { const r = await evaluate('anax3d.refraction'); return r.structures >= 2 && r.fields.length === 1 && r; }, `${label}: the structure field`);
        for (const on of [true, false]) {
          const r = JSON.parse(await evaluate(MEASURE(shapes[which], on)));
          const brief = `${label}, refraction ${on ? 'on' : 'off'}: ${JSON.stringify(r)}`;
          seen.push(brief);
          assert.ok(r.meshes === 1 && r.expected > 400, 'the view shows the shape under the water: ' + brief);
          assert.ok(r.both >= 0.9 * r.expected && r.extra <= 0.1 * r.expected, 'what lies under the water refracts whole, where its bent ray meets it: ' + brief);
          if (which === 'cube') assert.ok(r.count <= 3 && r.holes.every(n => n <= 2), 'the cube is one solid piece through the water: ' + brief);
        }
      }
      console.log('Submerged structures refracted whole: ' + seen.join('; '));
      // ADR 0076 amended: a submerged structure's sides show their own colour, whole. The cube again, now each face its own colour
      // (the sides darker than the top, as the renderer bakes each face's light) and its walls leaning out by 3 cm (so the top camera sees a sliver of
      // each wall along the top's edge, as at the owner's sunken cube). Orbited from the four diagonals, each face it shows is found pixel by pixel
      // (the pixel's ray, bent at the flat surface or straight, meets that face of the box first, before the bed; the face's rim of one pixel left out),
      // with refraction on and off: on, its mean colour is within SIDE_TOLERANCE of off's, and at most a handful of its pixels are darker than off's
      // darkest by SIDE_DARK. The page before shaded a side hit from the top's colour by its facing, and where the ray came in under a wall's sliver
      // from the sliver's colour (at the owner's cube, dark bands): here every side came out 26 to 35 too light; with the fix 6 to 9 apart (the fog
      // over the bent path, which is shorter).
      const faced = {east: [120, 126], north: [120, 126], z: [10, 13.5], open: true, lean: 0.03,
        colors: {top: magenta, west: [0.3, 0.04, 0.3], east: [0.4, 0.05, 0.4], south: [0.35, 0.05, 0.35], north: [0.25, 0.03, 0.25]}};
      const facedBytes = facedBox(faced);
      const facedName = `1-1000-1000-structure-${createHash('sha256').update(facedBytes).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, facedName), facedBytes);
      const withFaced = JSON.parse(JSON.stringify(withBoxes));
      withFaced.root.children[0].contents = [{uri: tileName}, {uri: facedName}];
      await writeIndex(withFaced);
      const SIDE_TOLERANCE = 12, SIDE_DARK = 24, SIDE_FEW = 12, FACES = ['none', 'top', 'west', 'east', 'south', 'north'];
      const SIDES = `(() => {
        const {renderer, camera, THREE} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const grab = on => { anax3d.setRefraction(on); anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        anax3d.setAerial(false);
        const images = {on: grab(true), off: grab(false)};
        anax3d.setAerial(true);
        anax3d.setRefraction(true);
        const o = anax3d.gridToWorld(0, 0, 0), eye = [camera.position.x - o.x, camera.position.y - o.y, camera.position.z - o.z];
        const lo = [256000 + ${faced.east[0]}, 256000 + ${faced.north[0]}, ${faced.z[0]}], hi = [256000 + ${faced.east[1]}, 256000 + ${faced.north[1]}, ${faced.z[1]}];
        // The face of the box the ray from p along d meets first within s1 metres: 0 none, 1 top, 2 west, 3 east, 4 south, 5 north.
        const faceOf = (p, d, s1) => { let a = 0, b = s1, axis = -1;
          for (let k = 0; k < 3; k++) { if (d[k] === 0) { if (p[k] < lo[k] || p[k] > hi[k]) return 0; continue; }
            const t1 = (lo[k] - p[k]) / d[k], t2 = (hi[k] - p[k]) / d[k]; if (Math.min(t1, t2) > a) { a = Math.min(t1, t2); axis = k; } b = Math.min(b, Math.max(t1, t2)); }
          if (!(a <= b) || axis < 0) return 0;
          return axis === 2 ? 1 : axis === 0 ? (d[0] > 0 ? 2 : 3) : (d[1] > 0 ? 4 : 5); };
        const eta = 1 / 1.333, v3 = new THREE.Vector3();
        const labels = {on: new Uint8Array(w * h), off: new Uint8Array(w * h)};
        for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
          v3.set((i + 0.5) / w * 2 - 1, (j + 0.5) / h * 2 - 1, 0.5).unproject(camera).sub(camera.position).normalize();
          const v = [v3.x, v3.y, v3.z];
          if (!(v[2] < 0)) continue;
          const s = (20 - eye[2]) / v[2], p = [eye[0] + v[0] * s, eye[1] + v[1] * s, 20];
          if (p[0] < 256000 || p[0] > 256256 || p[1] < 256000 || p[1] > 256256) continue;
          const c = -v[2], t = [eta * v[0], eta * v[1], eta * v[2] + eta * c - Math.sqrt(1 - eta * eta * (1 - c * c))];
          labels.on[j * w + i] = faceOf(p, t, (10 - 20) / t[2]);
          labels.off[j * w + i] = faceOf(p, v, (10 - 20) / v[2]);
        }
        // A face's pixels, its rim of one pixel left out (all eight neighbours show the same face).
        const inner = (label, k) => { const f = label[k]; if (!f) return 0; const x = k % w, y = (k - x) / w;
          if (x === 0 || y === 0 || x === w - 1 || y === h - 1) return 0;
          for (const q of [k - 1, k + 1, k - w, k + w, k - w - 1, k - w + 1, k + w - 1, k + w + 1]) if (label[q] !== f) return 0;
          return f; };
        const lum = (b, a) => 0.299 * b[a] + 0.587 * b[a + 1] + 0.114 * b[a + 2];
        const stats = {};
        for (const mode of ['on', 'off']) for (let k = 0; k < w * h; k++) {
          const f = inner(labels[mode], k);
          if (!f) continue;
          const s = (stats[f] ??= {on: {n: 0, sum: [0, 0, 0], lums: []}, off: {n: 0, sum: [0, 0, 0], lums: []}})[mode];
          s.n++; for (let c = 0; c < 3; c++) s.sum[c] += images[mode][4 * k + c]; s.lums.push(lum(images[mode], 4 * k));
        }
        const out = {};
        for (const [f, s] of Object.entries(stats)) {
          const floor = s.off.lums.length ? s.off.lums.reduce((m, x) => Math.min(m, x), 255) : 0;
          out[f] = {on: s.on.n, off: s.off.n, meanOn: s.on.sum.map(x => Math.round(x / Math.max(s.on.n, 1))), meanOff: s.off.sum.map(x => Math.round(x / Math.max(s.off.n, 1))),
            darkest: Math.round(floor), dark: s.on.lums.filter(x => x < floor - ${SIDE_DARK}).length};
        }
        return JSON.stringify(out);
      })()`;
      const orbit = [['from the south-west', '114,114,24,45,40'], ['from the south-east', '132,114,24,315,40'], ['from the north-east', '132,132,24,225,40'],
        ['from the north-west', '114,132,24,135,40']];
      const sides = [], measured = new Set();
      for (const [label, camera] of orbit) {
        await goto(base + `/3d?reload=600&reflections=off&bounds=off&labels=off&camera=1000,1000,${camera}`, "document.body?.dataset.preset === 'custom'");
        await until(async () => await field('allTilesLoaded') === 'true', `the faced cube ${label}: loaded`);
        await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === flatNormalName && state; }, `the faced cube ${label}: the water pass on`);
        await until(async () => { const r = await evaluate('anax3d.refraction'); return r.structures >= 1 && r.fields.length === 1 && r; }, `the faced cube ${label}: the structure field`);
        const faces = JSON.parse(await evaluate(SIDES));
        const brief = `the faced cube ${label}: ` + JSON.stringify(Object.fromEntries(Object.entries(faces).map(([f, s]) => [FACES[f], s])));
        sides.push(brief);
        const shown = Object.entries(faces).filter(([f, s]) => f >= 2 && s.on >= 300 && s.off >= 300);
        assert.ok(shown.length >= 2, 'the view shows two sides of the cube under the water: ' + brief);
        // The top is held to the streak check only: its bent path through the water is the shortest, so its fog differs most from off's.
        for (const [f, s] of [...shown, ...Object.entries(faces).filter(([f, s]) => f === '1' && s.on >= 300 && s.off >= 300)]) {
          const apart = Math.max(...s.meanOn.map((c, k) => Math.abs(c - s.meanOff[k])));
          if (f !== '1') {
            measured.add(FACES[f]);
            assert.ok(apart <= SIDE_TOLERANCE, `the ${FACES[f]} side shows its own colour through the water, as with refraction off (${apart} apart): ` + brief);
          }
          assert.ok(s.dark <= SIDE_FEW, `the ${FACES[f]} face has no dark streaks with refraction on (${s.dark} pixels darker than off's darkest by ${SIDE_DARK}): ` + brief);
        }
      }
      assert.deepEqual(['east', 'north', 'south', 'west'].filter(f => measured.has(f)), ['east', 'north', 'south', 'west'], 'the orbit measures all four sides: ' + sides.join('; '));
      console.log('Submerged sides shown in their own colour: ' + sides.join('; '));
      await writeIndex(waterIndex);
    }
    // A region edge (the band check, ADR 0076): from 40 m over region 1000, 60 m in from its west edge, looking west 30 degrees down. Near the edge the
    // bent ray comes to the open west face before it reaches the bed, beyond the critical angle: the face sends it back whole, down to the bed (ADR 0101), so no band
    // of what lies past the edge is seen, and nothing without an end.
    await goto(base + '/3d?reload=600&camera=1000,1000,60,128,40,270,30', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the edge view loaded');
    const edge = await compareWater(false, 'region edge', ['surface']);
    assert.ok(edge.surface.reflected > 20 && edge.surface.seen > 100 && edge.surface.deep === 0, 'the edge view has water over the bed, some of it seen in the open face: ' + JSON.stringify(edge.surface));
    bends(edge.surface, 'region edge');
    await compareWater(true, 'region edge', ['surface']);
    // The pane (the pane contract): from the void 20 m west of region 1000, level with the pane's middle (15 m), looking east. The
    // pane is an open face of the water with a flat surface: the bed seen through it below the eye along the bent ray (closer and compressed), nearly clear
    // for a sliver of water, with the sky's Fresnel reflection and the meniscus; above the eye (below the water's surface) the ray climbs to the top plane
    // beyond the critical angle and is totally reflected (no second, lowered image of the sky through the top), down to the bed or on with
    // nothing behind; the water's own deep colour only where the ray runs on with nothing behind; never black. The bent rays meet the bed at grazing
    // angles here, where the march's close calls are many: up to two pixels left out for each compared.
    await goto(base + '/3d?reload=600&camera=999,1000,236,128,15,90,0', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the pane view loaded');
    await compareWater(true, 'pane', ['pane'], 4, 2);
    // Shaded, within 6 levels: a totally reflected ray's crossing, refined at the sample the resolve kept, can show the bed's next row
    // (5.4 at a 70 m path); the terms above keep 4.
    const side = await compareWater(false, 'pane', ['pane'], 6, 2);
    assert.ok(side.pane.n > 200 && side.pane.seen > 20, 'the pane fills the view: ' + JSON.stringify({...side.pane, sliver: side.pane.sliver.length, far: side.pane.far.length, below: side.pane.below.length}));
    bends(side.pane, 'pane');
    // Nearly clear: the bed's red and green show through within 18 levels (the traced bed: 16 of red at 3.8 m); blue (40 in the bed) is lifted
    // by the face's Fresnel reflection of the sky.
    assert.ok(side.pane.sliver.length > 0 && side.pane.sliver.every(([drawn, behind]) => drawn.every((c, k) => Math.abs(c - behind[k]) <= (k === 2 ? 40 : 18))),
      `a sliver of water (under 4 m along the bent ray) is nearly clear: ${JSON.stringify(side.pane.sliver.slice(0, 6))} ${JSON.stringify(counts(side.pane))}`);
    assert.ok(side.pane.reflected > 20 && side.pane.below.length === 0,
      'seen from below the surface the pane shows the top plane totally reflecting, not the sky through it: ' + JSON.stringify(counts(side.pane)) + ' ' + side.pane.below.length);
    assert.ok([...side.pane.far, ...side.pane.mirror].every(c => Math.max(...c) >= 30), 'the pane is never black: ' + JSON.stringify(side.pane.far.slice(0, 4)));
    // The haze reads the water pass: with no haze ('sky') the canvas shows what the water drew, and its mask counts the pane as drawn where the opaque
    // pass drew nothing behind it (the canvas middle: the level ray crosses the region and leaves into the void).
    await evaluate("anax3d.setAerial(false)");
    await delay(300);
    const plainMiddle = await sampled(0.5);
    await evaluate("anax3d.setAerial('sky')");
    await delay(300);
    const skyMiddle = await sampled(0.5);
    assert.ok(plainMiddle.every((c, k) => Math.abs(c - skyMiddle[k]) <= 1), `the haze pass shows the water's colour: ${plainMiddle} ${skyMiddle}`);
    await evaluate("anax3d.setAerial('mask')");
    await delay(300);
    const maskMiddle = await sampled(0.5);
    assert.equal(maskMiddle[0], 255, 'the haze takes the pane\'s depth where nothing else was drawn: ' + maskMiddle);
    await evaluate('anax3d.setAerial(true)');
    // The 24-bit depth buffer: from 2 km east of region 1000's water and 1 km up, 30 degrees down, through a 10 degree field of view, region 1001's ramp
    // stands in front of region 1000's water. Where the water lies behind the land by more than the engine's depth tolerance (at least two 24-bit steps),
    // the land shows as the opaque pass drew it, and the far water is drawn as the reference says: within 10 levels at worst, as a pixel here spans about
    // a metre of the bed, whose pattern changes by up to 7.5 levels a metre, and the reference cannot follow the hardware's 24-bit rounding exactly.
    await goto(base + '/3d?reload=600&depth=standard&camera=1008,1000,0,180,1030,270,30,10', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the far view on the 24-bit buffer loaded');
    assert.equal(await evaluate('anax3d.stats.reversedDepth'), false);
    // The mean within 2 levels: the 24-bit depth's steps move the march's interpolated crossing on the bed by up to a texel.
    const farView = await compareWater(false, 'far, 24-bit depth', ['surface', 'land'], 10, 1, 2);
    // `?water=off`: the tile's own water and its opaque baked pane (the fixture's dark picture).
    await goto(base + '/3d?reload=600&water=off&camera=999,1000,236,128,15,90,0', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the pane view without the pass loaded');
    assert.deepEqual(await evaluate('[anax3d.water.on, anax3d.water.requested, anax3d.water.meshes]'), [false, false, 2]);
    await evaluate('anax3d.setAerial(false)');
    let bakedPane;
    await until(async () => { bakedPane = await sampled(0.5); return bakedPane.every((c, k) => Math.abs(c - [5, 30, 50][k]) <= 2); }, 'the baked pane drawn')
      .catch(error => { throw new Error(`${error.message}: ${bakedPane}`); });
    await evaluate('anax3d.setAerial(true)');
    const normalResponse = responses().find(response => response.url.endsWith('/3d/' + normalName));
    assert.equal(normalResponse?.status, 200);
    assert.equal(normalResponse.mimeType, 'image/png');
    const waterLater = page.events.slice(waterEvents);
    assert.equal(waterLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    assert.deepEqual(waterLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level))
      .map(event => event.params.entry.text), []);
    console.log(`The 3D page drew the water and its pane along the bent ray as the reference says (straight down ${JSON.stringify(counts(down.surface))}, ` +
      `edge ${JSON.stringify(counts(edge.surface))}, pane ${JSON.stringify(counts(side.pane))}, far on the 24-bit buffer ${JSON.stringify({surface: counts(farView.surface), land: farView.land.n})}), ` +
      `the baked water with the pass off (${wet}) and green land (${dry}).`);
    // What the water pass owns: the tile renderer disposes each tile's own baked water and pane materials and their pictures with the tile,
    // whether or not they were drawn; the pass disposes the surface materials it made; the pane material is shared and stays. From the pane view, with an
    // index polled every second: the baked materials drawn once (the pass off for a frame), then the tileset rebuilt twice (the index changed). The GL
    // textures and geometries come back to what they were, and the pass holds the meshes the scene has.
    await goto(base + '/3d?reload=1&camera=999,1000,236,128,15,90,0', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the churn view loaded');
    const memory = async () => JSON.parse(await evaluate(`(() => { anax3d.bench(1); const m = anax3d.renderer.info.memory; let held = 0;
      anax3d.scene.traverse(o => { if (o.isMesh && (o.userData.anaxKind === 'water' || o.userData.anaxKind === 'pane')) held++; });
      return JSON.stringify({textures: m.textures, geometries: m.geometries, meshes: anax3d.water.meshes, materials: anax3d.water.materials, held}); })()`));
    const revision = async () => Number(await field('tilesetRevision'));
    const rebuild = async (index, label) => {
      const before = await revision();
      await writeIndex(index);
      await until(async () => await revision() > before && await field('allTilesLoaded') === 'true', label, 60000);
      await delay(500);
    };
    await delay(500);
    const baseline = await memory();
    assert.deepEqual([baseline.meshes, baseline.materials, baseline.held], [2, 2, 2], JSON.stringify(baseline));
    // `allTilesLoaded` is true for a moment after a rebuild, before the new tileset has asked for its first tile, so on a busy machine a count read straight
    // after `rebuild` can see the new tileset still empty. The count asserted is unchanged: it is read once the page has had time to bring the tiles in.
    const memorySettled = async () => { await until(async () => isDeepStrictEqual(await memory(), baseline), 'the GL memory to settle', 15000).catch(() => {}); return memory(); };
    for (const turn of [1, 2]) {
      await evaluate('anax3d.setWater(false)');
      await delay(300);
      await evaluate('anax3d.bench(2)');
      await evaluate('anax3d.setWater(true)');
      await rebuild({...waterIndex, root: {...waterIndex.root, geometricError: 512 + turn}}, `the tileset rebuilt (${turn})`);
      const now = await memorySettled();
      assert.deepEqual(now, baseline, `after the baked water was drawn and the tileset rebuilt (${turn}), the GL resources and the pass's meshes are as before`);
    }
    // A root the renderer refuses: an index without `asset`. The tileset shown stays, the revision and the recorded index do not change, a
    // notice says it will be tried again, and the page polls on; once the index is readable again (a new one) it is built.
    const shownRevision = await revision();
    const failedEvents = page.events.length;
    const broken = {...waterIndex, root: {...waterIndex.root, geometricError: 600}};
    delete broken.asset;
    await writeIndex(broken);
    await until(async () => /could not be loaded.*tried again/.test(await evaluate("document.getElementById('notice').hidden ? '' : document.getElementById('notice').textContent")), 'the failure notice', 30000);
    await delay(2500); // two more polls fail the same way
    assert.equal(await revision(), shownRevision, 'a refused root does not replace the tileset shown');
    assert.deepEqual(await memory(), baseline, 'the tileset shown stays, and the refused one is disposed');
    assert.ok(await evaluate('anax3d.tiles !== null'));
    const retried = page.events.slice(failedEvents).filter(event => event.method === 'Network.responseReceived' && event.params.response.url.endsWith('/3d/tileset.json'));
    assert.ok(retried.length >= 3, 'the index is read again after a failure: ' + retried.length);
    await rebuild({...waterIndex, root: {...waterIndex.root, geometricError: 700}}, 'the tileset rebuilt from a readable index');
    assert.equal(await revision(), shownRevision + 1);
    assert.equal(await evaluate("document.getElementById('notice').hidden"), true, 'the notice goes once a tileset is built');
    assert.deepEqual(await memorySettled(), baseline);
    const failedLogs = page.events.slice(failedEvents).filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level))
      .map(event => event.params.entry.text);
    assert.ok(failedLogs.every(text => /tileset|TilesRenderer|asset/i.test(text)), 'only the refused root is reported: ' + JSON.stringify(failedLogs));
    console.log(`The water pass released what it made and the renderer what the tiles brought (${JSON.stringify(baseline)} after two rebuilds), and a refused tileset root kept the tileset shown and was tried again.`);
    {
      // The page-drawn ocean (ADR 0076): outside every region the page draws the water at the ocean's height itself, with the water pass's own
      // shader, and skips the server's ocean nodes (the root's `ocean` height and nodes marked `extras.anaximander.ocean.kind`). Region 1000 here has a bed at
      // 0 m under water at 20 m (deep, so the region's water and the bottomless ocean look alike), no pane, and region 1001 is land; the ocean's height is 20 m.
      // The fixture index also carries the one plain ocean node (ADR 0078) with real content, which the page must not fetch.
      const oceanLooks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 4, void: 0, sky: waterGolden.sky, looks: [defaultLook],
        regions: [{x: 1000, y: 1000, floor: 0, water: 20 * 256, cells: [0, 4096]}, {x: 1001, y: 1000, floor: 40 * 256, water: 20 * 256, cells: [0, 4096]}]}));
      const oceanLookName = `environment-${createHash('sha256').update(oceanLooks).digest('hex').slice(0, 16)}.json`;
      await writeFile(join(folder, oceanLookName), oceanLooks);
      await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: green, height: 40}]);
      const deepGlb = waterTile({bed: [40, 60, 50], baked: [0, 0, 255], bedHeight: 0, waterHeight: 20, depthCode: 255, lit: 255, depthRange: 64});
      const deepName = `1-1000-1000-${createHash('sha256').update(deepGlb).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, deepName), deepGlb);
      const oceanBytes = ramp([0.1, 0.2, 0.9], 0, 256);
      const plainName = `ocean-${createHash('sha256').update(oceanBytes).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, plainName), oceanBytes);
      const oceanIndex = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
      oceanIndex.root.children[0].content = {uri: deepName};
      oceanIndex.root.extras = {anaximander: {environment: oceanLookName, waterNormal: normalName, ocean: {height: 20}}};
      const oceanNode = (name, mark, x, y) => ({transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, 0, 1], geometricError: 0, refine: 'REPLACE', content: {uri: name},
        boundingVolume: {box: [128, 128, 20, 128, 0, 0, 0, 128, 0, 0, 0, 0.5]}, extras: {anaximander: {ocean: mark}}});
      oceanIndex.root.children.push(oceanNode(plainName, {kind: 'plain', source: 'fixture'}, 0, 0));
      await writeIndex(oceanIndex);
      const oceanEvents = page.events.length;
      // The frame the page drew, and the plane at the ocean's height along each pixel's ray (grid metres; j counts from the bottom, as GL reads).
      const OCEAN_FRAME = `
        const [water, ocean, aerial] = await Promise.all([import('/view3d-water.js'), import('/view3d-ocean.js'), import('/view3d-aerial.js')]);
        const {renderer, camera} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        const data = grab();
        camera.updateMatrixWorld();
        const shift = anax3d.gridToWorld(0, 0, 0), m = camera.matrixWorld.elements;
        const eye = [m[12] - shift.x, m[13] - shift.y, m[14] - shift.z];
        const unit = a => { const l = Math.hypot(...a); return a.map(c => c / l); };
        const right = unit([m[0], m[1], m[2]]), up = unit([m[4], m[5], m[6]]), forward = unit([-m[8], -m[9], -m[10]]);
        const tanY = Math.tan(camera.fov * Math.PI / 360), tanX = tanY * camera.aspect;
        const rayOf = (i, j) => { const x = (2 * (i + 0.5) / w - 1) * tanX, y = (2 * (j + 0.5) / h - 1) * tanY; return unit([0, 1, 2].map(k => right[k] * x + up[k] * y + forward[k])); };
        const hitAt = (i, j) => { const d = rayOf(i, j); if (!(d[2] < 0)) return null; const s = (20 - eye[2]) / d[2]; return {d, s, x: eye[0] + d[0] * s, y: eye[1] + d[1] * s}; };
        const colourAt = (i, j) => [0, 1, 2].map(k => data[(j * w + i) * 4 + k]);
        const look = (await (async () => { const p = aerial.parseLookFile(await (await fetch('/3d/${oceanLookName}')).json()); return p; })());
        const voidLook = look.looks[look.void];
        const wave = [${tilted.join(', ')}].map(c => c / 255 * 2 - 1);
      `;
      // The seam: from the void west of region 1000, 344 m from its west edge and 25 m above the water, looking east-northeast 5 degrees down, the ocean runs
      // out to region 1000's edge and the region's water begins. Across the edge (pairs of adjacent pixels, one on each side, both inside region 1000's rows,
      // with a same-side neighbour on each end) the colour must change no more than it does between neighbours on either side.
      const SEAM = `(async () => { ${OCEAN_FRAME}
        const cls = new Int8Array(w * h);
        for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
          const hit = hitAt(i, j);
          if (!hit || hit.s < 1 || hit.y < 256000 || hit.y >= 256256) continue;
          cls[j * w + i] = hit.x < 256000 ? 1 : hit.x < 256256 ? 2 : 0;
        }
        const gap = (a, b) => Math.max(...colourAt(a[0], a[1]).map((c, k) => Math.abs(c - colourAt(b[0], b[1])[k])));
        let n = 0, seam = 0, same = 0, worst = 0;
        for (const [di, dj] of [[1, 0], [0, 1]]) for (let j = 1; j < h - 2; j++) for (let i = 1; i < w - 2; i++) {
          const at = k => cls[(j + dj * k) * w + i + di * k];
          const sign = at(0) === 1 && at(1) === 2 ? 1 : at(0) === 2 && at(1) === 1 ? -1 : 0;
          if (!sign || at(-1) !== at(0) || at(2) !== at(1)) continue;
          const p = k => [i + di * k, j + dj * k];
          const across = gap(p(0), p(1)), beside = (gap(p(-1), p(0)) + gap(p(1), p(2))) / 2;
          n++; seam += across; same += beside; worst = Math.max(worst, across);
        }
        return JSON.stringify({n, seam: seam / Math.max(n, 1), same: same / Math.max(n, 1), worst});
      })()`;
      await goto(base + '/3d?reload=600&camera=998,1000,200,128,45,70,5', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the ocean view loaded');
      await until(async () => (await evaluate('anax3d.water')).on, 'the water pass on');
      const oceanState = await evaluate('anax3d.ocean');
      assert.deepEqual([oceanState.on, oceanState.requested, oceanState.drawn, oceanState.height, oceanState.skipped], [true, true, 'water', 20, 1], JSON.stringify(oceanState));
      await delay(500);
      const seam = JSON.parse(await evaluate(SEAM));
      assert.ok(seam.n > 100, 'the seam view has pixel pairs across the region edge: ' + JSON.stringify(seam));
      assert.ok(seam.seam <= seam.same + 2 && seam.worst <= 8, 'the ocean and the region water are one surface at the edge: ' + JSON.stringify(seam));
      // The control: without the ocean the pixels beside the edge are the sky, so the same measurement finds the seam.
      await evaluate('anax3d.setOcean(false)');
      await until(async () => (await evaluate('anax3d.ocean')).drawn === 'none', 'the ocean off');
      await delay(300);
      const noOcean = JSON.parse(await evaluate(SEAM));
      assert.ok(noOcean.n > 100 && noOcean.seam > seam.seam + 20, 'without the ocean the edge is a seam: ' + JSON.stringify({noOcean, seam}));
      await evaluate('anax3d.setOcean(true)');
      // The coastline (the owner's white dotted coast): from 156 m south of region 1001 (land, flat at 40 m) and 120 m over the ocean,
      // looking north 20 degrees down, the land's near and far edges stand against the ocean. The opaque pass is multisampled and the ocean is drawn after
      // it, so a silhouette pixel the land covers only in part once kept the clear colour (the sky's horizon) in its uncovered share: bright dots along
      // the coast. Each pixel on the coastline (a land pixel beside an ocean pixel, by the planes along their rays) must be no lighter than the land and
      // the ocean two pixels away on either side by more than 30 (of 765): the clear colour is lighter than both.
      const COASTLINE = `(async () => { ${OCEAN_FRAME}
        const what = (i, j) => {
          const d = rayOf(i, j);
          if (!(d[2] < 0)) return 0;
          const s40 = (40 - eye[2]) / d[2], x40 = eye[0] + d[0] * s40, y40 = eye[1] + d[1] * s40;
          if (x40 >= 256256 && x40 < 256512 && y40 >= 256000 && y40 < 256256) return 2;
          const s20 = (20 - eye[2]) / d[2], x20 = eye[0] + d[0] * s20, y20 = eye[1] + d[1] * s20;
          if (y20 >= 256000 && y20 < 256256 && x20 >= 256000 && x20 < 256512) return 0;
          return 1;
        };
        const light = (i, j) => colourAt(i, j).reduce((a, c) => a + c, 0);
        let n = 0, bright = 0, worst = -999, worstAt = null;
        for (let i = 2; i < w - 2; i++) for (let j = 3; j < h - 4; j++) {
          const a = what(i, j), b = what(i, j + 1);
          if (!((a === 1 && b === 2) || (a === 2 && b === 1))) continue;
          if (what(i, j - 2) !== a || what(i, j + 3) !== b) continue;
          const reference = Math.max(light(i, j - 2), light(i, j + 3));
          n++;
          for (const row of [j, j + 1]) {
            const over = light(i, row) - reference;
            if (over > worst) { worst = over; worstAt = {i, row, drawn: colourAt(i, row), land: colourAt(i, a === 2 ? j - 2 : j + 3), ocean: colourAt(i, a === 1 ? j - 2 : j + 3)}; }
            if (over > 30) bright++;
          }
        }
        return JSON.stringify({n, bright, worst, worstAt});
      })()`;
      await goto(base + '/3d?reload=600&camera=1001,999,128,100,140,0,20', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the coastline view loaded');
      await delay(500);
      const coastline = JSON.parse(await evaluate(COASTLINE));
      assert.ok(coastline.n > 200 && coastline.bright === 0, 'no bright or sky-coloured pixels along the coastline: ' + JSON.stringify(coastline));
      // The server's ocean nodes were skipped: their content was never requested, and nothing else failed.
      assert.deepEqual(responses().filter(response => /\/3d\/ocean-/.test(response.url)).map(response => response.url), [], 'the page does not fetch the server\'s ocean tiles');
      // To the horizon: over the open sea (nothing west of region 1000), level, the ocean fills every row from the horizon down. The haze's mask is red where
      // anything was drawn, so the topmost drawn row of the middle column is the horizon row (within pixels of the middle, as the plane meets the horizon).
      const column = async (fraction, shade) => {
        const shot = await page.call('Page.captureScreenshot', {format: 'png'});
        return evaluate(`(async () => {
          const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob('${shot.data}'), c => c.charCodeAt(0))], {type: 'image/png'}));
          const canvas = new OffscreenCanvas(bitmap.width, bitmap.height), context = canvas.getContext('2d');
          context.drawImage(bitmap, 0, 0);
          const box = anax3d.renderer.domElement.getBoundingClientRect();
          const x = Math.round(box.left + box.width * ${fraction});
          const {data} = context.getImageData(x, Math.round(box.top), 1, Math.round(box.height));
          return {rows: data.length / 4, red: Array.from({length: data.length / 4}, (_, r) => data[r * 4])};
        })()`);
      };
      await goto(base + '/3d?reload=600&camera=998,1000,128,128,40,270,0', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the horizon view loaded');
      await evaluate("anax3d.setAerial('mask')");
      await delay(500);
      const horizon = await column(0.5);
      const top = horizon.red.findIndex(c => c > 200);
      assert.ok(top > 0 && Math.abs(top - horizon.rows / 2) <= 3, `the ocean reaches the horizon (the middle row of ${horizon.rows}): the topmost drawn row is ${top}`);
      assert.ok(horizon.red.slice(top).every(c => c > 200), 'every row below the horizon is drawn');
      await evaluate('anax3d.setAerial(true)');
      // The coast fade: straight down from 500 m, the ripple strength (the diagnostic's red) against the server's weight (oceanRipple, pinned to OceanRing.Weight
      // by the golden vectors, as one minus oceanWeight), at every ocean pixel in rows of region 1000, and at 0, 128 and 256 m from its west edge: 255, 128 and 0.
      const COAST = `(async () => { ${OCEAN_FRAME}
        let n = 0, worst = 0;
        const at = {0: [], 128: [], 256: []};
        for (let j = 0; j < h; j++) for (let i = 0; i < w; i++) {
          const hit = hitAt(i, j);
          if (!hit || hit.y < 256001 || hit.y > 256255 || hit.x >= 256000) continue;
          const d = 256000 - hit.x, red = data[(j * w + i) * 4];
          n++; worst = Math.max(worst, Math.abs(red - (1 - ocean.oceanWeight(d)) * 255));
          for (const key of Object.keys(at)) if (Math.abs(d - Number(key)) < 1.5) at[key].push(red);
        }
        const mean = a => a.reduce((s, c) => s + c, 0) / Math.max(a.length, 1);
        return JSON.stringify({n, worst, marks: Object.fromEntries(Object.entries(at).map(([key, a]) => [key, [a.length, mean(a)]]))});
      })()`;
      await goto(base + '/3d?reload=600&camera=998,1000,240,128,500,0,90', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the coast view loaded');
      await evaluate("anax3d.setAerial(false); anax3d.setOcean('coast')");
      assert.equal((await evaluate('anax3d.ocean')).mode, 'coast');
      await delay(500);
      const coast = JSON.parse(await evaluate(COAST));
      assert.ok(coast.n > 2000 && coast.worst <= 4, 'the ripple strength falls with the distance from the coast as OceanRing.Weight says: ' + JSON.stringify(coast));
      for (const [metres, red] of [[0, 255], [128, 128], [256, 0]]) {
        const [count, mean] = coast.marks[metres];
        assert.ok(count > 0 && Math.abs(mean - red) <= 4, `the ripple strength ${metres} m from the coast: ${JSON.stringify(coast.marks)}`);
      }
      // The drawn ocean against the water reference (shadeOverScene with the waves flattened as the fade says and nothing behind), at the same pixels beyond
      // 15 m from the edge, from where no ray passes over it onto the bed: the same reference the region water is held to.
      const SHADED = `(async () => { ${OCEAN_FRAME}
        let n = 0, worst = 0, sum = 0, far = 0, edges = 0, edgeWorst = 0;
        for (let j = 0; j < h; j += 2) for (let i = 0; i < w; i += 2) {
          const hit = hitAt(i, j);
          if (!hit || hit.y < 256030 || hit.y > 256226 || hit.x >= 255985) continue;
          const d = 256000 - hit.x, ripple = (1 - ocean.oceanWeight(d)), flat = water.flatten(wave, ripple);
          // Under the ocean near the coast stands region 1000's west wall (ADR 0077), from the bed's 0 m down to the bottom, -120 m (the ocean's 20 m less the fade
          // depth of this look's water, 140 m). The bent ray (waterRay) that crosses the wall's plane between them ends there, and its path in the water is the length to it (the
          // wall's own colour is dark and the water in front of it all but opaque: it is the path that changes the in-scatter). Other rays go on to the bed in the region, or to nothing.
          const bent = water.refract(hit.d, water.refractionNormal(flat, flat, flat, look.looks[0].water));
          const sWall = bent[0] > 0 ? d / bent[0] : Infinity, zWall = 20 + bent[2] * sWall, yWall = hit.y + bent[1] * sWall;
          const path = zWall < 0 && zWall > -120 && yWall >= 256000 && yWall <= 256256 ? sWall : null;
          // The pixels the wall's bottom edge crosses are held to it too: where the opaque pass covers a pixel only in part, the water pass shades
          // the covered share through its path and the rest as deep water, so no thin line (dark where the pixel's depth sample missed the wall, the background's
          // colour where it hit) is drawn along the edge. Such a pixel's reference is the blend of the two, which lies between the path's colour and the deep one.
          const edge = Math.abs(zWall + 120) < 4 && yWall >= 256000 && yWall <= 256256;
          const shade = path_ => water.shadeOverScene({view: hit.d, distance: hit.s, path: path_, lit: 1, behind: [0, 0, 0], w1: flat, w2: flat, w3: flat, pane: false,
            glintSlope: water.GLINT_SLOPE, raw: [wave, wave, wave]}, look.looks[0], look.looks[0].water, voidLook, look.sky);
          const expected = shade(path), drawn = colourAt(i, j);
          const deep = edge ? shade(null) : expected;
          const e = Math.max(...expected.map((c, k) => Math.max(0, Math.min(c, deep[k]) * 255 - drawn[k], drawn[k] - Math.max(c, deep[k]) * 255)));
          if (edge) { edges++; edgeWorst = Math.max(edgeWorst, e); }
          n++; worst = Math.max(worst, e); sum += e; if (ripple === 0) far++;
        }
        return JSON.stringify({n, worst, mean: sum / Math.max(n, 1), far, edges, edgeWorst});
      })()`;
      await evaluate("anax3d.setOcean(true)");
      await delay(500);
      const shaded = JSON.parse(await evaluate(SHADED));
      assert.ok(shaded.n > 1500 && shaded.far > 100 && shaded.worst <= 4 && shaded.mean <= 1.5 && shaded.edges > 0, 'the ocean is drawn as the water reference says, along the wall\'s bottom edge too: ' + JSON.stringify(shaded));
      // `?water=off`: the water pass is off, so the ocean is drawn flat into the opaque pass: the water's own deep colour, nothing behind it and no surface terms.
      await goto(base + '/3d?reload=600&water=off&camera=998,1000,128,128,40,270,20', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the view without the water pass loaded');
      await evaluate('anax3d.setAerial(false)');
      await delay(500);
      const offState = await evaluate('anax3d.ocean');
      assert.deepEqual([offState.drawn, offState.skipped, (await evaluate('anax3d.water')).on], ['flat', 1, false], JSON.stringify(offState));
      const FLAT = `(async () => { ${OCEAN_FRAME}
        const first = look.looks[0], values = first.water;
        const kd = values.thick, ks = 1 / Math.max(values.light[0], 0.3);
        const inScatter = Math.pow(Math.min(kd / (kd + ks) * (1 - Math.pow(0.98, (kd + ks) * 4096)), 1), 1 / 1.7);
        const expected = values.fog.map(c => aerial.linearToSrgb(Math.min(aerial.srgbToLinear(c) * inScatter, 1))).map(c => aerial.toneForward(first, c) * 255);
        let n = 0, worst = 0;
        for (let j = 0; j < h; j += 4) for (let i = 0; i < w; i += 4) {
          const hit = hitAt(i, j);
          if (!hit || hit.s > 20000) continue;
          n++; worst = Math.max(worst, Math.max(...colourAt(i, j).map((c, k) => Math.abs(c - expected[k]))));
        }
        return JSON.stringify({n, worst, expected: expected.map(Math.round)});
      })()`;
      const flatDrawn = JSON.parse(await evaluate(FLAT));
      assert.ok(flatDrawn.n > 1000 && flatDrawn.worst <= 3, 'with the water pass off the ocean is the deep colour, one colour: ' + JSON.stringify(flatDrawn));
      const oceanLater = page.events.slice(oceanEvents);
      assert.deepEqual(oceanLater.filter(event => event.method === 'Network.responseReceived' && event.params.response.status >= 400).map(event => event.params.response.url), []);
      assert.equal(oceanLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
      assert.deepEqual(oceanLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
      console.log(`The page drew the ocean itself and skipped the server's plain ocean node (no ocean tile fetched): across the region edge ${seam.n} pixel pairs differed by ${seam.seam.toFixed(2)} ` +
        `(${seam.same.toFixed(2)} between neighbours, worst ${seam.worst}; without the ocean ${noOcean.seam.toFixed(1)}), ${coastline.n} coastline columns had no bright pixel (worst ${coastline.worst} over the land and ocean beside them), ` +
        `it reached the horizon row ${top} of ${horizon.rows}, the coast fade matched ` +
        `OceanRing.Weight on ${coast.n} pixels (worst ${coast.worst.toFixed(1)} of 255; 0, 128, 256 m: ${[0, 128, 256].map(m => coast.marks[m][1].toFixed(0)).join(', ')}), the open sea matched the water reference ` +
        `on ${shaded.n} pixels (worst ${shaded.worst.toFixed(1)}, mean ${shaded.mean.toFixed(2)}; ${shaded.edges} along the wall's bottom edge, worst ${shaded.edgeWorst.toFixed(1)}), and with the water pass off it was the flat deep colour (${flatDrawn.n} pixels, worst ${flatDrawn.worst.toFixed(1)}).`);
    }
    {
      // The coast (ADR 0101): a region's water and the ocean at the same height are one water, over a region that stands in it as a pillar. The row of regions stands in
      // the void: 1000 and 1001 side by side, level with the ocean over beds 8 m and 16 m deep, the second with a water look of its own; 1004, a column 20 m over the
      // ocean, its panes standing on the ocean; 1007, a pit 10 m under it; and 1010, whose ground climbs from 12 m to 28 m, from west to east, so its south and north
      // edges cross the shore. Two regions north of the column, whose water is clear, stands land with a building.
      const other = {...defaultLook, water: {...defaultLook.water, fog: [90, 600, 640]}}, glass = {...defaultLook, water: {...defaultLook.water, thick: 2560}}, sand = [150, 140, 110];
      const coastLooks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 4, void: 0, sky: waterGolden.sky, looks: [defaultLook, other, glass],
        regions: [[1000, 12, 20, 0], [1001, 4, 20, 1], [1004, 12, 40, 2], [1004, 0, 20, 0, 1002], [1007, 4, 10, 0], [1010, 12, 20, 1]].sort((a, b) => (a[4] ?? 1000) - (b[4] ?? 1000) || a[0] - b[0]).map(([x, floor, water, look, y = 1000]) => ({x, y, floor: floor * 256, water: water * 256, cells: [look, 4096]}))}));
      const coastLookName = `environment-${createHash('sha256').update(coastLooks).digest('hex').slice(0, 16)}.json`;
      await writeFile(join(folder, coastLookName), coastLooks);
      const code = depth => Math.round(255 * Math.sqrt(Math.max(depth, 0) / 64));
      const coastTiles = {1000: {bedHeight: 12, waterHeight: 20, depthCode: code(8)}, 1001: {bedHeight: 4, waterHeight: 20, depthCode: code(16)},
        1004: {bedHeight: 12, waterHeight: 40, depthCode: code(28), pane: [40, 60, 200], sides: 'WESN', paneFrom: 20}, 1007: {bedHeight: 4, waterHeight: 10, depthCode: code(6)},
        1010: {bedHeight: e => 12 + e / 16, waterHeight: 20, depthCode: x => code(8 - (x + 0.5) / 4), depthRange: 64, across: 64}};
      await writeTileset(folder, [...Object.keys(coastTiles).map(x => ({x: Number(x), y: 1000, color: green, height: 40})), {x: 1004, y: 1002, color: green, height: 40, structure: [0.9, 0.2, 0.7]}]);
      const coastIndex = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
      for (const [i, [x, tile]] of Object.entries(coastTiles).entries()) {
        const bytes = waterTile({bed: sand, baked: [0, 0, 255], lit: 255, sun: 255, ...tile});
        const name = `1-${x}-1000-${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, name), bytes);
        coastIndex.root.children[i].content = {uri: name};
      }
      coastIndex.root.extras = {anaximander: {environment: coastLookName, waterNormal: normalName, ocean: {height: 20}}};
      await writeIndex(coastIndex);
      const coastEvents = page.events.length;
      const coastView = async (camera, query = '', reload = 600) => {
        await goto(base + `/3d?reload=${reload}&camera=${camera}${query}`, "document.body?.dataset.preset === 'custom'");
        await until(async () => await field('allTilesLoaded') === 'true' && (await evaluate('anax3d.water')).on && (query.includes('caustics=off') || (await evaluate('anax3d.caustics')).layer), 'the coast loaded');
        await delay(300);
      };
      const shots = process.env.ANAX_DEMO_SHOTS ?? null; // a folder for the views' pictures (for a look at them)
      const keep = async name => { if (shots) { await mkdir(shots, {recursive: true}); await writeFile(join(shots, name + '.png'), Buffer.from((await page.call('Page.captureScreenshot', {format: 'png'})).data, 'base64')); } };
      const measured = {}, failures = [];
      const regionsAt = {level: ['1000,1000', '1001,1000', '1010,1000'], others: ['1004,1000', '1007,1000', '1004,1002']};
      const stands = [[1000, 12, 20], [1001, 4, 20], [1004, 12, 40], [1007, 4, 10], [1010, 12, 20]].map(([x, bed, water]) => ({x, y: 1000, bed, water, slope: x === 1010 ? 1 / 16 : 0}));
      const met = {ground: 0, cliff: 0, nothing: 0};
      for (const [name, camera, far] of [['from the ocean', '999,1000,231,128,45,90,40', 400], ['from inside', '1000,1000,25,128,45,270,40', 400], ['across the corner', '999,999,238,238,45,45,40', 400],
        ['another look, from the ocean', '1002,1000,25,128,45,270,40', 400], ['another look, from inside', '1001,1000,231,128,45,90,40', 400], ['where two depths meet', '1000,999,250,220,60,0,45', 400],
        ['beside a beach', '1010,999,40,231,45,0,45', 75], ['the cliff from low over the ocean', '999,1000,236,128,24,90,35', 400], ['straight down', '1000,1000,0,128,90,0,89', null]]) {
        await coastView(camera);
        await keep(name.replaceAll(/[ ,]+/g, '-'));
        const seen = {line: far && JSON.parse(await evaluate(lineExpression({...regionsAt, far}))),
          ground: JSON.parse(await evaluate(groundExpression({regions: stands, wave: tilted.map(c => c / 255 * 2 - 1), look: coastLookName}))), clear: JSON.parse(await evaluate(clearExpression))};
        assert.ok((!far || seen.line.crossings > 100) && seen.ground.ground + seen.ground.cliff + seen.ground.nothing > 1000, `the edge is in view ${name}: ` + JSON.stringify(seen));
        for (const what of Object.keys(met)) met[what] += seen.ground[what];
        measured[name] = seen;
        const fault = edgeFault(seen);
        if (fault) failures.push(`${name}: ${fault}`);
      }
      assert.deepEqual(failures, [], 'under one water at one level stand a region\'s ground and its cliff, and nothing beyond: ' + JSON.stringify(measured));
      assert.ok(Object.values(met).every(n => n > 500), 'the views show the ground, the cliff and the deep: ' + JSON.stringify(met));
      // Nothing is built outside a region but the walls under its edge.
      const outside = JSON.parse(await evaluate(`JSON.stringify((() => { const o = anax3d.gridToWorld(0, 0, 0), out = []; anax3d.scene.traverse(m => { if (!m.isMesh || !m.visible || m.name === 'anax-ocean') return;
        m.geometry.computeBoundingBox(); const b = m.geometry.boundingBox.clone().applyMatrix4(m.matrixWorld), x = [b.min.x - o.x, b.max.x - o.x], y = [b.min.y - o.y, b.max.y - o.y];
        if (Math.floor((x[0] + 0.01) / 256) !== Math.floor((x[1] - 0.01) / 256) || y[0] < 255999.99 || y[1] > 256256.01) out.push([m.name, ...x, ...y]); }); return out; })())`));
      assert.deepEqual(outside, [], 'no mesh reaches out of its region\'s square');
      // Raised water with its open sides (ADR 0101): what is seen through them. From the south, level with the middle of 1004's column, the building behind it shows through both
      // sides where it stands, as through a pane of glass; the sky beside it.
      for (const [name, camera] of [['the column', '1003,1000,226,128,60,90,60'], ['through the column', '1004,999,128,196,32,0,0'], ['out of the column', '1004,1000,128,200,46,0,12'], ['the pit', '1006,1000,226,128,50,90,60'],
        ['the pit from inside', '1007,1000,30,128,45,270,60'], ['the open ocean', '1000,1010,128,128,60,30,20']]) {
        await coastView(camera);
        await keep(name.replaceAll(' ', '-'));
        if (name !== 'through the column') continue;
        const through = JSON.parse(await evaluate(`JSON.stringify((() => { anax3d.setAerial(false); anax3d.bench(1); const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, b = new Uint8Array(4 * w);
          gl.readPixels(0, h >> 1, w, 1, gl.RGBA, gl.UNSIGNED_BYTE, b); anax3d.setAerial(true); const red = Array.from({length: w}, (_, i) => b[4 * i] > b[4 * i + 1] + 30); return {w, h, first: red.indexOf(true), last: red.lastIndexOf(true)}; })())`));
        // The building is 56 m wide, 672 m from the eye; the column between them is 256 m thick, through which it is seen as if that much of the way were 1 / 1.333 as long.
        const wide = 56 / (672 - 256 * (1 - 1 / 1.333)) * through.h / 2 / Math.tan(Math.PI / 6);
        assert.ok(through.first > 0 && Math.abs(through.last - through.first + 1 - wide) <= 3 && Math.abs(through.first + through.last - through.w) <= 4,
          `the building behind the column shows through both its sides, ${wide.toFixed(1)} pixels wide: ` + JSON.stringify(through));
      }
      // The pit (ADR 0101 amended): the ocean's own side stands round it. From above, from low outside, and from inside: every pixel of the side, and of all that stands round it, is
      // drawn by the page, none is the clear colour or the sky, and the side stands where it should. So it does with refraction off, and with the water pass off, flat.
      const pits = {};
      for (const [name, camera, query = ''] of [['the pit from the ocean', '1006,1000,226,128,50,90,40'], ['across the pit from low outside', '1006,1000,200,100,24,85,10'], ['a corner of the pit from inside', '1007,1000,128,128,16,45,0'],
        ['the pit\'s side from close', '1007,1000,236,128,18,90,5'], ['down over the pit\'s corner', '1007,1000,4,4,60,225,80'], ['the same with refraction off', '1007,1000,128,128,16,45,0', '&refraction=off'],
        ['the same without the water pass', '1007,1000,128,128,16,45,0', '&water=off']]) {
        if (query.includes('water=off')) {
          await goto(base + `/3d?reload=600&camera=${camera}${query}`, "document.body?.dataset.preset === 'custom'");
          await until(async () => await field('allTilesLoaded') === 'true', 'the pit without the water pass');
          await delay(300);
        } else await coastView(camera, query);
        await keep(name.replaceAll(/[ ,']+/g, '-'));
        pits[name] = JSON.parse(await evaluate(pitExpression({regions: stands, smoothed: query.includes('water=off')})));
      }
      assert.ok(Object.values(pits).every(seen => seen.side > 3000 && seen.probed === 40), 'the ocean\'s side is in each view: ' + JSON.stringify(pits));
      for (const [name, seen] of Object.entries(pits)) assert.ok(seen.bare === 0 && seen.off < 0.5, `${name}: the ocean's side has no hole and stands in its place: ` + JSON.stringify(seen));
      // The pit's water reflects the side, in place of the sky: seen low over the water, the side fills the mirror up to its height.
      await coastView('1007,1000,60,128,12,90,2', '&reflections=best');
      const reflected = JSON.parse(await evaluate(`JSON.stringify((() => { anax3d.setAerial(false); anax3d.setWater('mirror'); anax3d.bench(6); const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight, b = new Uint8Array(4);
        const v = anax3d.gridToWorld(1008 * 256, 1000 * 256 + 128, 2 * 10 - 13).project(anax3d.camera); gl.readPixels(Math.round((v.x + 1) / 2 * w), Math.round((v.y + 1) / 2 * h), 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, b);
        anax3d.setWater(true); anax3d.setAerial(true); return {share: b[0], plane: b[2], panes: anax3d.stats.paneMirrors}; })())`));
      assert.ok(reflected.share > 240 && reflected.plane > 250, 'the pit\'s water mirrors the ocean\'s side 3 m up on it: ' + JSON.stringify(reflected));
      assert.equal(reflected.panes, 0, 'the side takes no mirror of its own');
      assert.equal((await evaluate('anax3d.skirts')).sides, 1, 'the pit alone has sides');
      // After rebuilds the GL resources are what they were.
      await coastView('1000,1000,0,128,90,0,89', '', 1);
      const coastMemory = async () => JSON.parse(await evaluate('(() => { anax3d.bench(2); const m = anax3d.renderer.info.memory; return JSON.stringify({textures: m.textures, geometries: m.geometries}); })()'));
      const coastHeld = await coastMemory();
      for (let turn = 1; turn <= 2; turn++) {
        await rebuild({...coastIndex, root: {...coastIndex.root, geometricError: 512 + turn}}, `the coast rebuilt (${turn})`);
        await until(async () => isDeepStrictEqual(await coastMemory(), coastHeld), `the coast's GL resources as before (${turn}): ${JSON.stringify(coastHeld)}`, 10000);
      }
      const coastLater = page.events.slice(coastEvents);
      assert.equal(coastLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
      assert.deepEqual(coastLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
      console.log('Region water met the ocean at its level as one water over a pillar: ' + Object.entries(measured).map(([name, {line, ground}]) =>
        `${name} ${ground.ground} pixels of ground, ${ground.cliff} of cliff and ${ground.nothing} of the deep within ${ground.worst.toFixed(1)} levels${line ? `, the line ${line.line.toFixed(1)} (${line.beside.toFixed(1)} beside it)` : ''}, ` +
        'the clear colour nowhere').join('; ') + '.');
      console.log('The ocean had its own side over a pit: ' + Object.entries(pits).map(([name, seen]) => `${name} ${seen.side} pixels, within ${seen.off.toFixed(2)} % of its place`).join('; ') + '; no pixel of the clear colour, and the pit\'s water mirrors it.');
    }
    {
      // Reflections (ADR 0076): the water mirrors what stands above it. Region 1000 is water at 20 m over a bed at 10 m with a flat normal map (no
      // wave offset), region 1001 is flat ground at 0 m (under the water's plane, so the mirror leaves it out) with the magenta block, 60 m tall, at east 100
      // to 156 m and north 100 to 156 m. No ocean. From 25 m over the middle of region 1000, looking east and level, the block's west face (east 256356) is
      // reflected in the water: the point 40 m up on it, at north 128, is seen at the pixel of its mirror image 0 m up (40 m reflected about 20 m), and that
      // pixel's reflected ray runs 183.5 m from the water to the face. A pixel whose mirror image misses the block (north 230) reflects the sky.
      const flat = png(4, 4, () => [128, 128, 255, 255]);
      const flatName = `water-normal-${createHash('sha256').update(flat).digest('hex').slice(0, 16)}.png`;
      await writeFile(join(folder, flatName), flat);
      // Region 1000's water also has its west pane (10 to 20 m, facing the void), and region 998, two regions west, a second magenta block, whose
      // east face (east 255644) the pane reflects to an eye between them; the eye looks away from it, so only the pane's mirror loads its tile.
      await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: green, height: 0, structure: magenta},
        {x: 998, y: 1000, color: green, height: 0, structure: magenta}]);
      const poolGlb = waterTile({bed: [60, 90, 70], baked: [0, 0, 255], bedHeight: 10, waterHeight: 20, depthCode: DEPTH_CODE, lit: 255, pane: [40, 60, 200]});
      const poolName = `1-1000-1000-${createHash('sha256').update(poolGlb).digest('hex').slice(0, 16)}.glb`;
      await writeFile(join(folder, poolName), poolGlb);
      const mirrorIndex = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
      mirrorIndex.root.children[0].content = {uri: poolName};
      mirrorIndex.root.extras = {anaximander: {environment: waterLookName, waterNormal: flatName}};
      await writeIndex(mirrorIndex);
      const mirrorEvents = page.events.length;
      const face = {x: 256356, y: 256128, z: 40}, sky = {x: 256356, y: 256230, z: 40};
      const along = Math.hypot(face.x - (256128 + (face.x - 256128) * 5 / 25), face.z - 20);
      // The drawn pixel (and its mirror diagnostic) where the reflection of a point should be: the point's mirror image projected by the page's camera.
      const MIRROR_READ = `(async () => {
        const {renderer, camera} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const at = (data, p) => { const v = anax3d.gridToWorld(p.x, p.y, 40 - p.z).project(camera); const i = Math.round((v.x + 1) / 2 * w - 0.5), j = Math.round((v.y + 1) / 2 * h - 0.5);
          return [...data.subarray((j * w + i) * 4, (j * w + i) * 4 + 3)]; };
        const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        anax3d.setAerial(false);
        anax3d.bench(6); // the mirror eases in over a few frames
        anax3d.setWater('mirror');
        const terms = grab();
        anax3d.setWater(true);
        const shaded = grab();
        anax3d.setAerial(true);
        return JSON.stringify({face: at(terms, ${JSON.stringify(face)}), sky: at(terms, ${JSON.stringify(sky)}), faceShaded: at(shaded, ${JSON.stringify(face)}),
          skyShaded: at(shaded, ${JSON.stringify(sky)}), reflections: anax3d.reflections, planes: anax3d.stats.mirrorPlanes});
      })()`;
      // Pinned by the URL: 'best' renders the mirror at full resolution from the first frame.
      await goto(base + '/3d?reload=600&reflections=best&camera=1000,1000,128,128,25,90,0', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the mirror view loaded');
      await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === flatName && state; }, 'the water pass on with the flat normal map');
      await delay(500);
      const seen = {};
      for (const tier of ['best', 'full', 'reduced', 'off']) {
        if (tier !== 'best') await evaluate(`anax3d.setReflections('${tier}')`);
        seen[tier] = JSON.parse(await evaluate(MIRROR_READ));
        assert.deepEqual([seen[tier].reflections.tier, seen[tier].reflections.pinned], [tier, tier], JSON.stringify(seen[tier].reflections));
      }
      for (const tier of ['best', 'full']) {
        const {face: f, sky: s, faceShaded, skyShaded, planes, reflections} = seen[tier];
        assert.equal(planes, 1, `${tier}: one mirror, region 1000's water plane: ${JSON.stringify(reflections)}`);
        assert.equal(reflections.scale, tier === 'best' ? 1 : 0.5);
        // Red: the mirror's share in the reflection; green: the reflected stretch / 256 m (8 bits: a level is a metre); blue: the plane's share, eased in.
        assert.ok(f[0] > 240 && Math.abs(f[1] - along / 256 * 255) <= 6 && f[2] > 250, `${tier}: the block's face is reflected where its mirror image lies (${along.toFixed(1)} m along): ${f}`);
        assert.ok(s[0] === 0 && s[2] > 250, `${tier}: beside the block the water reflects the sky: ${s}`);
        // Shaded: the reflection turns the water toward the block's magenta there, and leaves the sky's reflection beside it as it was with reflections off.
        const tint = c => (c[0] + c[2]) / 2 - c[1];
        assert.ok(tint(faceShaded) > tint(seen.off.faceShaded) + 30, `${tier}: the drawn water shows the block: ${faceShaded} (off ${seen.off.faceShaded})`);
        assert.ok(skyShaded.every((c, k) => Math.abs(c - seen.off.skyShaded[k]) <= 2), `${tier}: the sky's reflection is unchanged: ${skyShaded} (off ${seen.off.skyShaded})`);
      }
      // 'reduced' mirrors the ocean alone (none here), and 'off' draws none: the diagnostic shows no mirror.
      for (const tier of ['reduced', 'off']) {
        assert.equal(seen[tier].planes, 0, `${tier}: no mirror drawn`);
        assert.ok(seen[tier].face[0] === 0 && seen[tier].face[2] === 0, `${tier}: the water reflects the sky alone: ${seen[tier].face}`);
      }
      // The reflected leg's haze: with the haze on, the 'legs' diagnostic gives the transmittance of the leg from the water to the block's face
      // (red), of the whole leg (green) and its in-scatter (blue), which must be legPieces and along of view3d-aerial.js (the haze pass's own walk, from
      // the water point along the reflected ray) for the same water point and ray, within 8 bits once the haze pass has hazed them over the eye's leg.
      // Beside the block the leg runs to the sky (red = green).
      const LEGS = `(async () => {
        const ref = await import('/view3d-aerial.js'), controls = await import('/view3d-controls.js');
        const parsed = ref.parseLookFile(await (await fetch('/3d/${waterLookName}')).json());
        const {renderer, camera} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        anax3d.setReflections('best');
        anax3d.bench(6);
        anax3d.setWater('legs');
        anax3d.bench(1);
        const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b);
        anax3d.setWater(true);
        const eye = controls.cameraPosition(anax3d.getView()), e = camera.matrixWorld.elements;
        const axes = [[e[0], e[1], e[2]], [e[4], e[5], e[6]], [e[8], e[9], e[10]]];
        const out = {};
        for (const [name, q] of [['face', ${JSON.stringify(face)}], ['sky', ${JSON.stringify(sky)}]]) {
          const v = anax3d.gridToWorld(q.x, q.y, 40 - q.z).project(camera), i = Math.round((v.x + 1) / 2 * w - 0.5), j = Math.round((v.y + 1) / 2 * h - 0.5);
          const image = [q.x, q.y, 40 - q.z], t = (eye[2] - 20) / (eye[2] - image[2]);
          const p = eye.map((c, k) => c + (image[k] - c) * t), d = image.map((c, k) => c - eye[k]), l = Math.hypot(...d);
          const r = [d[0] / l, d[1] / l, -d[2] / l];
          const cut = name === 'face' ? Math.hypot(q.x - p[0], q.y - p[1], q.z - p[2]) : Infinity;
          const legs = ref.legPieces(parsed, p, r, cut), eyeDir = ref.legEyeDir(r, [0, 0, 1], axes);
          const looks = pieces => pieces.map(([look, metres]) => [parsed.looks[look], metres]);
          const near = ref.along(looks(legs.near), r, eyeDir), whole = ref.along(looks([...legs.near, ...legs.far]), r, eyeDir);
          const leg = [near.transmittance[0], whole.transmittance[0], Math.min(1, whole.additive[1])];
          // The diagnostic is drawn into the water pass's output, which the haze pass then hazes over the eye's own leg (eye to water) like any drawn
          // colour: the expected pixel is the leg's terms through apply, over pathPieces of the eye's ray, as the haze pass's own comparison does.
          const ray = d.map(c => c / l), eyeRay = axes.map(a => a[0] * ray[0] + a[1] * ray[1] + a[2] * ray[2]);
          const eyeLeg = ref.pathPieces(parsed, eye, ray, Infinity, true).pieces;
          const shown = ref.apply(leg, parsed.looks[ref.lookAt(parsed, p[0], p[1])], looks(eyeLeg), ray, eyeRay);
          out[name] = {drawn: [...b.subarray((j * w + i) * 4, (j * w + i) * 4 + 3)], leg: leg.map(c => c * 255), expected: shown.map(c => c * 255),
            pieces: legs.near.length + legs.far.length};
        }
        return JSON.stringify(out);
      })()`;
      const legs = JSON.parse(await evaluate(LEGS));
      for (const [name, {drawn, leg, expected, pieces}] of Object.entries(legs)) {
        assert.ok(pieces > 0 && leg[1] < 250, `${name}: the reflected leg runs through fog: ${JSON.stringify(legs[name])}`);
        assert.ok(drawn.every((c, k) => Math.abs(c - expected[k]) <= 3), `${name}: the reflected leg's haze is the JS reference's: ${JSON.stringify(legs[name])}`);
      }
      assert.ok(legs.face.leg[0] > legs.face.leg[1] + 3, `the leg to the face is shorter than the leg to the sky: ${JSON.stringify(legs.face)}`);
      // The panes' own mirrors: from 50 m west of region 1000's west pane, 15 m up and looking east, the pane reflects what stands behind the eye.
      // The middle of the pane, straight ahead, reflects the block in region 998 (356 m back along the reflected ray, past the 'mirror' diagnostic's 256 m);
      // a point 108 m south on the pane reflects the sky beside it. On 'best' and 'full' the pane plane has its mirror; on 'reduced' and 'off' none.
      const PANE_READ = `(async () => {
        const {renderer, camera} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        anax3d.bench(6);
        anax3d.setWater('mirror');
        anax3d.bench(1);
        const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b);
        anax3d.setWater(true);
        const at = q => { const v = anax3d.gridToWorld(...q).project(camera), i = Math.round((v.x + 1) / 2 * w - 0.5), j = Math.round((v.y + 1) / 2 * h - 0.5);
          return [...b.subarray((j * w + i) * 4, (j * w + i) * 4 + 3)]; };
        const r = anax3d.reflections;
        const visible = [...anax3d.tiles.visibleTiles].map(tile => tile.content?.uri.split('-').slice(1, 3).join(',')).sort();
        return JSON.stringify({block: at([256000, 256128, 15]), sky: at([256000, 256020, 15]), panes: r.panes, drawn: r.panesDrawn, tier: r.tier, visible});
      })()`;
      await goto(base + '/3d?reload=600&reflections=best&camera=999,1000,206,128,15,90,0', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the pane view loaded');
      await delay(500);
      const panes = {};
      for (const tier of ['best', 'full', 'reduced', 'off']) {
        await evaluate(`anax3d.setReflections('${tier}')`);
        await until(async () => await field('allTilesLoaded') === 'true', `the pane view's tiles for ${tier}`);
        panes[tier] = JSON.parse(await evaluate(PANE_READ));
      }
      for (const tier of ['best', 'full']) {
        const {block, sky: beside, drawn, panes: planes} = panes[tier];
        assert.deepEqual([drawn, planes.map(p => [p.axis, p.coord, p.outward])], [1, [[0, 256000, -1]]], `${tier}: the west pane's plane is mirrored: ${JSON.stringify(panes[tier])}`);
        // Region 998's tile is shown for the pane's mirror camera alone (the tile renderer gets the mirror cameras, with their own depth convention).
        assert.ok(panes[tier].visible.includes('998,1000'), `${tier}: the tile behind the eye is shown for the mirror: ${JSON.stringify(panes[tier])}`);
        assert.ok(block[0] > 240 && block[1] > 250 && block[2] > 250, `${tier}: the pane reflects the block behind the eye: ${JSON.stringify(panes[tier])}`);
        assert.ok(beside[0] === 0 && beside[2] > 250, `${tier}: beside it the pane reflects the sky: ${JSON.stringify(panes[tier])}`);
      }
      for (const tier of ['reduced', 'off']) {
        assert.equal(panes[tier].drawn, 0, `${tier}: no pane mirror`);
        assert.ok(panes[tier].block[0] === 0, `${tier}: the pane reflects the sky alone: ${JSON.stringify(panes[tier])}`);
        assert.ok(!panes[tier].visible.includes('998,1000'), `${tier}: with no mirror the tile behind the eye is not shown: ${JSON.stringify(panes[tier])}`);
      }
      await goto(base + '/3d?reload=600&reflections=off&camera=1000,1000,128,128,25,90,0', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the mirror view loaded again');
      // GL memory: the mirror's render targets go when the tier is off, so the textures and geometries return to what they were before any
      // reflection was drawn, through two rounds of best and off.
      const memory = async () => JSON.parse(await evaluate(`(() => { anax3d.bench(2); const m = anax3d.renderer.info.memory; return JSON.stringify({textures: m.textures, geometries: m.geometries}); })()`));
      const baseline = await memory();
      for (const turn of [1, 2]) {
        await evaluate("anax3d.setReflections('best')");
        const on = await memory();
        assert.ok(on.textures >= baseline.textures + 2, `the mirror holds its colour and depth textures (${turn}): ${JSON.stringify({on, baseline})}`);
        await evaluate("anax3d.setReflections('off')");
        assert.deepEqual(await memory(), baseline, `with reflections off again the GL memory is as before (${turn})`);
      }
      // Unpinned, the ladder starts off and chooses from the frame time ('auto'); the page never fails while it measures.
      await evaluate("anax3d.setReflections('auto')");
      await evaluate('anax3d.bench(4)');
      const auto = await evaluate('anax3d.reflections');
      assert.ok(auto.pinned === null && ['off', 'reduced', 'full', 'best'].includes(auto.tier), JSON.stringify(auto));
      const mirrorLater = page.events.slice(mirrorEvents);
      assert.equal(mirrorLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
      assert.deepEqual(mirrorLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
      console.log(`The water reflected the block where its mirror image lies at best and full (best ${seen.best.face}, full ${seen.full.face}; ${along.toFixed(1)} m along), ` +
        `the sky beside it, nothing at reduced and off, and GL memory returned to ${JSON.stringify(baseline)} after the mirror was released twice. ` +
        `The reflected leg's haze matched the JS reference (face ${legs.face.drawn} for ${legs.face.expected.map(c => c.toFixed(1))}, sky ${legs.sky.drawn} for ` +
        `${legs.sky.expected.map(c => c.toFixed(1))}), and the west pane reflected the block behind the eye at best and full (${panes.best.block}, ${panes.full.block}), the sky beside it, nothing at reduced and off.`);

      // Linden plants (ADR 0080): region 1001 is the grove fixture the renderer baked (eng/map-demo/testdata, from PlantInstanceBakeTests): flat ground 30 m
      // up whose drape holds the trees' baked shadows, and its plant content of instanced species models, beside region 1000's pool at 20 m. The grove draws
      // as instanced meshes, its shadow is on the ground beside it, and the water mirrors it.
      const groveProbes = JSON.parse(await readFile('eng/map-demo/testdata/grove-probes.json', 'utf8'));
      const groveNames = [];
      for (const file of ['grove-terrain.glb', 'grove-plants.glb']) {
        const bytes = await readFile(join('eng/map-demo/testdata', file));
        const name = `1-1001-1000-${file === 'grove-plants.glb' ? 'plants-' : ''}${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, name), bytes);
        groveNames.push(name);
      }
      const groveIndex = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
      const groveTile = groveIndex.root.children.find(tile => tile.transform[12] === 1001 * 256);
      delete groveTile.content;
      groveTile.contents = groveNames.map(uri => ({uri}));
      groveTile.boundingVolume = {box: [128, 128, 38, 128, 0, 0, 0, 128, 0, 0, 0, 18]};
      await writeIndex(groveIndex);
      const groveEvents = page.events.length;
      // The plants' meshes hidden or shown, and a frame's pixels at grid points (null: off the canvas).
      const GROVE_READ = (points, setup = '') => `(async () => {
        const {renderer, camera, scene} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        ${setup}
        const plants = [];
        scene.traverse(o => { if (o.userData.anaxPlant) plants.push(o); });
        const grab = shown => { for (const o of plants) o.visible = shown; anax3d.bench(6); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        const at = (data, q) => { const v = anax3d.gridToWorld(...q).project(camera), i = Math.round((v.x + 1) / 2 * w - 0.5), j = Math.round((v.y + 1) / 2 * h - 0.5);
          return i < 0 || j < 0 || i >= w || j >= h ? null : [...data.subarray((j * w + i) * 4, (j * w + i) * 4 + 3)]; };
        const shown = grab(true), hidden = grab(false);
        for (const o of plants) o.visible = true;
        let changed = 0;
        for (let k = 0; k < shown.length; k += 4) if (Math.abs(shown[k] - hidden[k]) + Math.abs(shown[k + 1] - hidden[k + 1]) + Math.abs(shown[k + 2] - hidden[k + 2]) > 30) changed++;
        const points = ${JSON.stringify(points)};
        return JSON.stringify({changed, instanced: plants.filter(o => o.isInstancedMesh).length, instances: plants.filter(o => o.isInstancedMesh).reduce((n, o) => n + o.count, 0),
          cut: plants.every(o => [].concat(o.material).every(m => !(m.alphaTest > 0) || (!m.alphaToCoverage && m.map?.userData?.anaxCoverageMips === true))),
          structures: anax3d.refraction.structures,
          shown: points.map(q => at(shown, q)), hidden: points.map(q => at(hidden, q))});
      })()`;
      // Straight down over the grove, the haze off: the trees draw, as instanced meshes; the ground in their shadow is darker than open ground.
      const groundPoint = ([x, y]) => [256256 + x, 256000 + y, groveProbes.ground];
      await goto(base + '/3d?reload=600&reflections=off&camera=1001,1000,100,120,260,0,90', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the grove loaded');
      const down = JSON.parse(await evaluate(GROVE_READ([...groveProbes.shadow.map(groundPoint), groundPoint(groveProbes.open)], 'anax3d.setAerial(false);')));
      await evaluate('anax3d.setAerial(true)');
      // The plant content holds one node per species, each a mesh of bark and leaves: two instanced meshes per species with both, all the instances in each.
      assert.ok(down.instanced >= groveProbes.species && down.instances >= groveProbes.instances, `the grove is drawn as instanced meshes: ${JSON.stringify(down)}`);
      assert.ok(down.changed > 2000, `the trees draw: ${down.changed} pixels change when they are hidden`);
      assert.ok(down.cut, 'the leaves are cut boolean at their mask (no alpha to coverage), their pictures given the coverage-keeping mip chain');
      assert.ok(down.structures >= down.instanced, `the structure fields hold the plants' meshes too: ${down.structures}`);
      // The opaque pass's resolved alpha is the share of each pixel the scene covered. Over the grove's flat ground every sample is
      // covered, crowns or not, so no pixel there may read as partly covered. With alpha to coverage the leaves wrote their fragment alpha (below 1
      // at a texel's edge) into the samples they covered, those pixels read as silhouettes, and the water and ocean passes mixed their colour into
      // the crowns (the owner's report: a hard-edged "corner of the land" and a band through the trees over the sea, gone with refraction off).
      const COVERAGE_READ = `(() => {
        const {camera} = anax3d, gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        let i0 = w, j0 = h, i1 = 0, j1 = 0;
        for (const [x, y] of [[4, 4], [252, 4], [4, 252], [252, 252]]) {
          const v = anax3d.gridToWorld(256256 + x, 256000 + y, ${groveProbes.ground}).project(camera), i = (v.x + 1) / 2 * w, j = (v.y + 1) / 2 * h;
          i0 = Math.min(i0, i); j0 = Math.min(j0, j); i1 = Math.max(i1, i); j1 = Math.max(j1, j);
        }
        const rect = [Math.max(0, i0) + 2, Math.max(0, j0) + 2, Math.min(w, i1) - 2, Math.min(h, j1) - 2];
        anax3d.bench(3);
        return JSON.stringify({rect, ...anax3d.readCoverage(rect)});
      })()`;
      const coverage = JSON.parse(await evaluate(COVERAGE_READ));
      assert.ok(coverage.pixels > 100000 && coverage.empty === 0 && coverage.partial === 0 && coverage.full === coverage.pixels,
        `over the grove's ground every pixel is wholly covered, the crowns' included: ${JSON.stringify(coverage)}`);
      const brightness = c => c[0] + c[1] + c[2];
      const open = down.hidden.at(-1), shaded = down.hidden.slice(0, -1);
      assert.ok(open && shaded.every(c => c && brightness(c) < brightness(open) - 40), `the trees' baked shadow is on the ground beside them: ${JSON.stringify({open, shaded})}`);
      // With the ocean at 20 m in the void around the regions, from the grove's west edge 40 m up and looking east 2 degrees down,
      // the crowns stand in front of the ground and, between the horizon and the region's east edge, the ocean (the owner's band). A crown's pixels
      // (those the plants change), less a one-pixel rim, are the same with the ocean drawn and not (the band: with alpha to coverage the ocean
      // blended itself into crown pixels it took for silhouettes), with refraction on and off (the switch also compiles the ocean without REFRACT;
      // it failed to, so the page logged "program not valid"), and with everything else hidden (what is behind a leaf never shows through it).
      // One frame per call (each a few seconds under software WebGL), kept on the page, then compared.
      const CROWN_GRAB = (name, plantsOn, othersOn, refraction, sea) => `(() => {
        const {renderer, scene} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const plants = [], others = [];
        scene.traverse(o => { if (!o.isMesh) return; let plant = false; for (let p = o; p; p = p.parent) if (p.userData?.anaxPlant) plant = true; (plant ? plants : others).push(o); });
        const was = others.map(o => o.visible);
        for (const o of plants) o.visible = ${plantsOn};
        others.forEach((o, k) => { o.visible = ${othersOn} && was[k]; });
        anax3d.setRefraction(${refraction});
        anax3d.setOcean(${sea});
        anax3d.bench(4);
        const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b);
        for (const o of plants) o.visible = true;
        others.forEach((o, k) => { o.visible = was[k]; });
        anax3d.setRefraction(true);
        anax3d.setOcean(true);
        (window.anaxCrowns ??= {})['${name}'] = b;
        return true;
      })()`;
      const CROWN_COMPARE = `(() => {
        const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        const {lit, dry, unbent, bare, alone} = window.anaxCrowns;
        delete window.anaxCrowns;
        const crown = new Uint8Array(w * h);
        for (let i = 0; i < w * h; i++) crown[i] = Math.abs(lit[4 * i] - bare[4 * i]) + Math.abs(lit[4 * i + 1] - bare[4 * i + 1]) + Math.abs(lit[4 * i + 2] - bare[4 * i + 2]) >= 24 ? 1 : 0;
        const differs = (a, b, i) => Math.max(Math.abs(a[4 * i] - b[4 * i]), Math.abs(a[4 * i + 1] - b[4 * i + 1]), Math.abs(a[4 * i + 2] - b[4 * i + 2])) > 6;
        let interior = 0, sea = 0, bent = 0, behind = 0;
        for (let y = 1; y < h - 1; y++) for (let x = 1; x < w - 1; x++) {
          const i = y * w + x;
          if (!(crown[i] && crown[i - 1] && crown[i + 1] && crown[i - w] && crown[i + w] && crown[i - w - 1] && crown[i - w + 1] && crown[i + w - 1] && crown[i + w + 1])) continue;
          interior++;
          if (differs(lit, dry, i)) sea++;
          if (differs(lit, unbent, i)) bent++;
          if (differs(lit, alone, i)) behind++;
        }
        return JSON.stringify({interior, sea, bent, behind});
      })()`;
      await writeIndex({...groveIndex, root: {...groveIndex.root, extras: {anaximander: {...groveIndex.root.extras?.anaximander, ocean: {height: 20}}}}});
      await goto(base + '/3d?reload=600&reflections=off&camera=1001,1000,0,128,40,90,2', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the grove seen from its west edge');
      await until(async () => (await evaluate('anax3d.water')).on && (await evaluate('anax3d.ocean')).drawn === 'water', 'the water pass and the ocean on for the crowns');
      await delay(500);
      for (const [name, ...shown] of [['lit', true, true, true, true], ['dry', true, true, true, false], ['unbent', true, true, false, true],
        ['bare', false, true, true, true], ['alone', true, false, true, true]])
        await evaluate(CROWN_GRAB(name, ...shown));
      const crowns = JSON.parse(await evaluate(CROWN_COMPARE));
      await evaluate('anax3d.bench(2)');
      await writeIndex(groveIndex);
      assert.ok(crowns.interior > 2000, `the crowns fill the view: ${JSON.stringify(crowns)}`);
      assert.ok(crowns.sea <= crowns.interior / 200, `the crowns are the same with the ocean behind them and without: ${JSON.stringify(crowns)}`);
      assert.ok(crowns.bent <= crowns.interior / 200, `the crowns are the same with refraction on and off: ${JSON.stringify(crowns)}`);
      assert.ok(crowns.behind <= crowns.interior / 200, `nothing behind the crowns shows through them: ${JSON.stringify(crowns)}`);
      // From the pool, level and looking east at 25 m: the water mirrors the tall trees (their crowns' mirror images about the 20 m plane).
      const tall = groveProbes.tops.filter(([, , z]) => z > 40).map(([x, y, z]) => [256256 + x, 256000 + y, 40 - z]);
      await goto(base + '/3d?reload=600&reflections=best&camera=1000,1000,128,128,25,90,0', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the grove seen from the pool');
      await until(async () => { const state = await evaluate('anax3d.water'); return state.on && state.normalMap === flatName && state; }, 'the water pass on for the grove');
      await delay(500);
      const mirrored = JSON.parse(await evaluate(GROVE_READ(tall)));
      const differs = mirrored.shown.filter((c, k) => c && mirrored.hidden[k] && Math.abs(brightness(c) - brightness(mirrored.hidden[k])) > 20).length;
      assert.ok(differs * 2 >= tall.length, `the water mirrors the trees: ${differs} of ${tall.length} mirror images change when they are hidden: ${JSON.stringify(mirrored)}`);
      assert.equal(await evaluate('anax3d.stats.mirrorPlanes'), 1);
      const groveLater = page.events.slice(groveEvents);
      assert.equal(groveLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
      assert.deepEqual(groveLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
      console.log(`The grove drew as ${down.instanced} instanced meshes of ${down.instances} instances (${down.changed} pixels from above), its baked shadow on the ground ` +
        `(${shaded.map(brightness).join(', ')} against ${brightness(open)} in the open), and the water mirrored ${differs} of ${tall.length} tall crowns. ` +
        `Over its ground ${coverage.full} of ${coverage.pixels} pixels read as wholly covered; from its west edge over the ocean, of ${crowns.interior} crown pixels ` +
        `${crowns.sea} changed with the ocean off, ${crowns.bent} with refraction off and ${crowns.behind} with everything else hidden.`);

      // The plants' baked light (ADR 0082): the night grove fixture (PlantInstanceBakeTests) in region 1001's place: four trees of one species
      // under a moon in the west, a control, one with a building on its west that shades most of its crown, one with a warm lamp on its east, one
      // under a blue projector. Straight down, the haze off, each tree's drawn pixels (those that change when the plants are hidden) are summed with
      // the light on and off (`anax3d.setPlantLight`): against the control, the shaded tree darkens more, the lamp's tree warms and the projector's turns blue.
      const nightProbes = JSON.parse(await readFile('eng/map-demo/testdata/night-grove-probes.json', 'utf8'));
      const nightNames = [];
      for (const [file, kind] of [['night-grove-terrain.glb', ''], ['night-grove-structure.glb', 'structure-'], ['night-grove-plants.glb', 'plants-']]) {
        const bytes = await readFile(join('eng/map-demo/testdata', file));
        const name = `1-1001-1000-${kind}${createHash('sha256').update(bytes).digest('hex').slice(0, 16)}.glb`;
        await writeFile(join(folder, name), bytes);
        nightNames.push(name);
      }
      groveTile.contents = nightNames.map(uri => ({uri}));
      await writeIndex(groveIndex);
      const nightEvents = page.events.length;
      await goto(base + '/3d?reload=600&reflections=off&camera=1001,1000,40,120,190,0,90', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the night grove loaded');
      await until(async () => { const light = await evaluate('anax3d.plantLight'); return light.grids >= nightProbes.trees.length && light; }, 'the night grove\'s light read');
      const NIGHT_READ = `(async () => {
        const {renderer, camera, scene} = anax3d;
        const gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        anax3d.setAerial(false);
        const plants = [];
        scene.traverse(o => { if (o.userData.anaxPlant) plants.push(o); });
        const grab = (shown, light) => { for (const o of plants) o.visible = shown; anax3d.setPlantLight(light); anax3d.bench(6); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
        const on = grab(true, true), off = grab(true, false), hidden = grab(false, true);
        for (const o of plants) o.visible = true;
        anax3d.setPlantLight(true);
        anax3d.setAerial(true);
        const trees = ${JSON.stringify(nightProbes.trees)}.map(({role, box}) => {
          let i0 = w, j0 = h, i1 = -1, j1 = -1;
          for (let c = 0; c < 8; c++) {
            const v = anax3d.gridToWorld(256256 + box[c & 1 ? 3 : 0], 256000 + box[c & 2 ? 4 : 1], box[c & 4 ? 5 : 2]).project(camera);
            const i = (v.x + 1) / 2 * w, j = (v.y + 1) / 2 * h;
            i0 = Math.min(i0, i); j0 = Math.min(j0, j); i1 = Math.max(i1, i); j1 = Math.max(j1, j);
          }
          const sums = {on: [0, 0, 0], off: [0, 0, 0], pixels: 0};
          for (let j = Math.max(0, Math.floor(j0)); j <= Math.min(h - 1, Math.ceil(j1)); j++)
            for (let i = Math.max(0, Math.floor(i0)); i <= Math.min(w - 1, Math.ceil(i1)); i++) {
              const k = (j * w + i) * 4;
              if (Math.abs(off[k] - hidden[k]) + Math.abs(off[k + 1] - hidden[k + 1]) + Math.abs(off[k + 2] - hidden[k + 2]) <= 6) continue;
              sums.pixels++;
              for (let c = 0; c < 3; c++) { sums.on[c] += on[k + c]; sums.off[c] += off[k + c]; }
            }
          return {role, inside: i0 >= 0 && j0 >= 0 && i1 < w && j1 < h, ...sums};
        });
        return JSON.stringify({trees, light: anax3d.plantLight});
      })()`;
      const night = JSON.parse(await evaluate(NIGHT_READ));
      const tree = role => night.trees.find(t => t.role === role);
      for (const t of night.trees) assert.ok(t.inside && t.pixels > 100, `the ${t.role} tree is in view and drawn: ${JSON.stringify(night)}`);
      const sum = c => c[0] + c[1] + c[2];
      const ratio = (t, c = null) => (c === null ? sum(t.on) / Math.max(1, sum(t.off)) : t.on[c] / Math.max(1, t.off[c]));
      const [control, shadedTree, lampTree, projectorTree] = ['control', 'shaded', 'lamp', 'projector'].map(tree);
      assert.ok(night.light.on && night.light.meshes >= 1 && night.light.grids >= 4, `the page lit the plants: ${JSON.stringify(night.light)}`);
      assert.ok(ratio(shadedTree) < ratio(control) - 0.1, `the building's shadow darkens the shaded crown more than the control's own shade: ${JSON.stringify(night.trees)}`);
      assert.ok(ratio(lampTree, 0) > ratio(control, 0) + 0.1 && ratio(lampTree, 0) - ratio(lampTree, 2) > ratio(control, 0) - ratio(control, 2) + 0.1,
        `the lamp's side of its crown is lit and warmer: ${JSON.stringify(night.trees)}`);
      assert.ok(ratio(projectorTree, 2) - ratio(projectorTree, 0) > ratio(control, 2) - ratio(control, 0) + 0.1, `the projector's light is blue on its crown: ${JSON.stringify(night.trees)}`);
      const nightLater = page.events.slice(nightEvents);
      assert.equal(nightLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
      assert.deepEqual(nightLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
      const show = t => `${t.role} ${ratio(t).toFixed(2)} (r ${ratio(t, 0).toFixed(2)}, b ${ratio(t, 2).toFixed(2)})`;
      console.log(`The plants' baked light (light on / off, over ${night.trees.map(t => t.pixels).join(', ')} pixels): ${night.trees.map(show).join('; ')}; ` +
        `${night.light.grids} grids in ${night.light.bytes} bytes.`);
    }
    // The skirts (ADR 0075): region 1002 has a flat top 30 m up, a skirt under its south edge and a checkered picture whose mean, the colour
    // its coarse mips show, is (204, 128, 51) (a read from a fine level shows 230 or 178 in red). The page draws
    // the skirt with its own material: the drape read at the edge from a coarse mip, the depth gradient and the strata, and `?strata=off` leaves the strata out. The
    // drawn pixels on the wall must be what the JS reference (view3d-skirt.js, which the golden vectors pin) gives for the picked point, within float32 and 8 bits.
    const wall = [0.8, 0.5, 0.2];
    await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1002, y: 1000, color: wall, height: 30, skirt: {checker: [26, 12, 9]}}]);
    const skirtEvents = page.events.length;
    const SKIRT_COMPARE = `(async () => {
      const ref = await import('/view3d-skirt.js');
      const gl = anax3d.renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
      const grab = () => { anax3d.bench(1); const b = new Uint8Array(w * h * 4); gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, b); return b; };
      const out = {};
      for (const [name, on] of [['strata', true], ['plain', false]]) {
        anax3d.setStrata(on);
        const data = grab();
        let n = 0, worst = 0, sum = 0, lowest = 255, highest = 0;
        for (let j = 0; j < 40; j++) for (let i = 0; i < 64; i++) {
          const cx = (i + 0.5) / 64 * (w - 1), cy = (j + 0.5) / 40 * (h - 1), o = ((h - 1 - Math.round(cy)) * w + Math.round(cx)) * 4;
          const hit = anax3d.pick((Math.round(cx) + 0.5) * anax3d.renderer.domElement.clientWidth / w, (Math.round(cy) + 0.5) * anax3d.renderer.domElement.clientHeight / h);
          // The wall: on the south edge of region 1002 (y = 256000), under its top (30 m) and above its foot.
          if (!hit || Math.abs(hit[1] - 256000) > 0.05 || hit[2] < 0.3 || hit[2] > 29.7) continue;
          const expected = ref.skirtColour([204 / 255, 128 / 255, 51 / 255], 30 - hit[2], hit[0], hit[1], hit[2], on).map(c => c * 255);
          let d = 0;
          for (let c = 0; c < 3; c++) d = Math.max(d, Math.abs(expected[c] - data[o + c]));
          worst = Math.max(worst, d); sum += d; n++;
          lowest = Math.min(lowest, data[o]); highest = Math.max(highest, data[o]);
        }
        out[name] = {n, worst, mean: sum / Math.max(1, n), lowest, highest};
      }
      anax3d.setStrata(true);
      return JSON.stringify(out);
    })()`;
    // From the south, level with the wall's middle, looking north.
    await goto(base + '/3d?reload=600&camera=1002,999,100,100,15,0,5', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the skirt view loaded');
    await delay(500);
    const skirtResult = JSON.parse(await evaluate(SKIRT_COMPARE));
    for (const [name, result] of Object.entries(skirtResult)) {
      assert.ok(result.n > 300, `${name}: the wall fills enough of the view: ${JSON.stringify(result)}`);
      assert.ok(result.worst <= 4 && result.mean <= 1.5, `${name}: the skirt is drawn as the JS reference says: ${JSON.stringify(skirtResult)}`);
    }
    assert.ok(skirtResult.strata.highest - skirtResult.strata.lowest > skirtResult.plain.highest - skirtResult.plain.lowest, 'the strata add to the spread of the wall\'s lightness');
    // The walls are the page's own (ADR 0077): one mesh under each region's border, single-sided. Region 1002's picture is textured, so its walls take the
    // page's shader (a flat-coloured terrain's walls are a single-sided copy of its own material, so a neighbouring flat tile in view adds a MeshBasicMaterial wall). The server's skirts are not drawn.
    const skirtMeshes = JSON.parse(await evaluate(`JSON.stringify((() => { const found = []; for (const tile of anax3d.tiles.activeTiles) tile.engineData?.scene?.traverse(m => { if (m.isMesh && m.userData.anaxKind === 'skirt') found.push({name: m.name, material: m.material.type, side: m.material.side, map: Boolean(m.material.map), attribute: Boolean(m.geometry.getAttribute('_anaxskirt'))}); }); return found; })())`));
    assert.ok(skirtMeshes.length >= 1 && skirtMeshes.every(m => ['RawShaderMaterial', 'MeshBasicMaterial'].includes(m.material)), JSON.stringify(skirtMeshes));
    assert.ok(skirtMeshes.every(m => m.name === 'anax-wall' && m.side === 0 && m.attribute), 'every skirt is a wall of the page\'s own, single-sided: ' + JSON.stringify(skirtMeshes));
    assert.ok(skirtMeshes.filter(m => m.material === 'RawShaderMaterial').length >= 1 && skirtMeshes.filter(m => m.material === 'RawShaderMaterial').every(m => m.map), 'the textured region\'s wall is the page shader with the terrain picture: ' + JSON.stringify(skirtMeshes));
    const tileWalls = await evaluate('anax3d.skirts');
    assert.ok(tileWalls.dropped >= 1 && tileWalls.built >= tileWalls.dropped, 'a wall for each tile (the flat fixture has no server skirt), and each server skirt left out: ' + JSON.stringify(tileWalls));
    const skirtLater = page.events.slice(skirtEvents);
    assert.equal(skirtLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    assert.deepEqual(skirtLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
    console.log(`The 3D page drew a skirt as the reference says (strata ${JSON.stringify(skirtResult.strata)}, plain ${JSON.stringify(skirtResult.plain)}).`);
    {
      // Skirts built by the page (ADR 0077). The index names an ocean at 20 m and a look whose water has `thick` 3200 (kd 2: a fade depth of 140 m),
      // so every wall hangs to -120 m. Region 1000 is flat at 30 m with the server's skirt under its south edge (which the page leaves out) and region 1001 flat at
      // 6 m beside it: a cliff of 24 m along their seam at east 256256, the crack of two levels of detail (the lower tile's edge a long way under the higher
      // one's). From the low side, level with the cliff's middle, an open seam shows what is behind the higher tile; with the walls it shows the wall.
      const wallLooks = Buffer.from(JSON.stringify({format: 'anaximander-aerial', version: 4, void: 0, sky: waterGolden.sky, looks: [defaultLook],
        regions: [{x: 1000, y: 1000, floor: 0, water: 0, cells: [0, 4096]}, {x: 1001, y: 1000, floor: 0, water: 0, cells: [0, 4096]}]}));
      const wallLookName = `environment-${createHash('sha256').update(wallLooks).digest('hex').slice(0, 16)}.json`;
      await writeFile(join(folder, wallLookName), wallLooks);
      await writeTileset(folder, [{x: 1000, y: 1000, color: wall, height: 30, skirt: {checker: [26, 12, 9]}}, {x: 1001, y: 1000, color: green, height: 6, skirt: true}]);
      const wallIndex = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
      wallIndex.root.extras = {anaximander: {environment: wallLookName, ocean: {height: 20}}};
      await writeIndex(wallIndex);
      const wallEvents = page.events.length;
      await goto(base + '/3d?reload=600&aerial=off&camera=1001,1000,100,128,15,270,0', "document.body?.dataset.preset === 'custom'");
      await until(async () => { const state = await evaluate('anax3d.aerial'); return state.file && state; }, 'the wall look loaded');
      await until(async () => await field('allTilesLoaded') === 'true', 'the wall view loaded');
      await delay(500);
      // The rule: bottom = ocean height - fade depth(kd 2) = 20 - 140.
      const skirts = await until(async () => { const state = await evaluate('anax3d.skirts'); return state.built === 2 && state; }, 'both walls built');
      const {boxesLowered, ...wallCounts} = skirts;
      assert.deepEqual(wallCounts, {bottom: -120, built: 2, triangles: 16, dropped: 2, sides: 1},
        'two tiles, each wall of four edges and two triangles an edge; both servers\' skirts left out; the lower one lies under the ocean, whose side stands round it');
      // The boxes the renderer culls by reach the walls' bottom: the fixture's boxes start near the terrain, as the server's do once it
      // ships no skirts, and a box that stops there would let a coastal tile, walls and all, be culled from a low view over the void. Every node read so far.
      const boxes = JSON.parse(await evaluate(`JSON.stringify((() => {
        const out = [];
        const walk = tile => { const obb = tile.engineData?.boundingVolume?.obb;
          if (obb) out.push({bottom: obb.transform.elements[14] - obb.box.max.z * obb.transform.elements[10], json: tile.boundingVolume.box[2] - Math.abs(tile.boundingVolume.box[11])});
          for (const child of tile.children ?? []) walk(child); };
        walk(anax3d.tiles.root);
        return out; })())`));
      assert.ok(boxesLowered >= 3 && boxes.length >= 3 && boxes.every(b => b.bottom <= -120 + 1e-6 && b.json <= -120 + 1e-6),
        'every node\'s culling box reaches the walls\' bottom: ' + JSON.stringify({boxesLowered, boxes}));
      // The walls' own geometry: on the tile's border, hanging from the terrain's height to the rule's bottom and nowhere deeper, facing outward, with the
      // terrain's own UV and the depth below the top in `_anaxskirt`.
      const geometry = JSON.parse(await evaluate(`JSON.stringify((() => {
        const out = [];
        for (const tile of anax3d.tiles.activeTiles) tile.engineData?.scene?.traverse(m => {
          if (!m.isMesh || m.userData.anaxKind !== 'skirt') return;
          const p = m.geometry.getAttribute('position'), d = m.geometry.getAttribute('_anaxskirt'), uv = m.geometry.getAttribute('uv'), index = m.geometry.getIndex();
          let lowest = Infinity, highest = -Infinity, off = 0, inward = 0, depthErrors = 0;
          for (let i = 0; i < p.count; i++) { lowest = Math.min(lowest, p.getY(i)); highest = Math.max(highest, p.getY(i)); }
          for (let i = 0; i < p.count; i++) {
            if (![0, 256].includes(p.getX(i)) && ![0, -256].includes(p.getZ(i))) off++;
            // A flat tile: each vertex is on the top (depth 0) or at the bottom, a depth of the whole drop below it.
            const expected = p.getY(i) === highest ? 0 : highest - p.getY(i);
            if (Math.abs(d.getX(i) - expected) > 1e-3) depthErrors++;
          }
          for (let t = 0; t < index.count; t += 3) {
            const [a, b, c] = [0, 1, 2].map(k => index.getX(t + k));
            const u = [p.getX(b) - p.getX(a), p.getY(b) - p.getY(a), p.getZ(b) - p.getZ(a)], v = [p.getX(c) - p.getX(a), p.getY(c) - p.getY(a), p.getZ(c) - p.getZ(a)];
            const n = [u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]];
            const cx = (p.getX(a) + p.getX(b) + p.getX(c)) / 3 - 128, cz = (p.getZ(a) + p.getZ(b) + p.getZ(c)) / 3 + 128;
            if (n[0] * cx + n[2] * cz <= 0) inward++;
          }
          out.push({lowest, highest, off, inward, depthErrors, vertices: p.count, triangles: index.count / 3, material: m.material.type, side: m.material.side,
            uvInRange: Array.from({length: uv.count}, (_, i) => uv.getX(i) >= 0 && uv.getX(i) <= 1 && uv.getY(i) >= 0 && uv.getY(i) <= 1).every(Boolean)});
        });
        return out;
      })())`));
      assert.equal(geometry.length, 2);
      for (const g of geometry) {
        assert.equal(g.lowest, -120, 'no wall bottom above the rule, none deeper: ' + JSON.stringify(g));
        assert.deepEqual([g.off, g.inward, g.depthErrors, g.vertices, g.triangles, g.side, g.uvInRange], [0, 0, 0, 8, 8, 0, true], JSON.stringify(g));
      }
      assert.deepEqual(geometry.map(g => g.highest).sort((a, b) => a - b), [6, 30], 'the walls start at each tile\'s own edge height');
      // The server's skirt is not drawn: every mesh with a `_anaxskirt` attribute is one of the page's walls, and the scene holds no other (the server's primitive
      // has four vertices and is named by the loader's primitive index, the walls `anax-wall`).
      const others = JSON.parse(await evaluate(`JSON.stringify((() => { const found = []; anax3d.scene.traverse(m => { if (m.isMesh && m.geometry.getAttribute('_anaxskirt') && m.name !== 'anax-wall') found.push(m.name); }); return found; })())`));
      assert.deepEqual(others, [], 'the server\'s skirt primitives are not in the scene');
      // The seam: from the low side, the cliff from 7 m to 27 m over 8 stations along it. Every one reads the wall (the depth's own hit is at the seam) and none shows
      // the clear colour, the page's background, that an open seam shows through to.
      const seam = JSON.parse(await evaluate(`JSON.stringify((() => {
        const {camera, renderer} = anax3d, gl = renderer.getContext(), w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
        anax3d.bench(1);
        camera.updateMatrixWorld();
        const data = new Uint8Array(w * h * 4);
        gl.readPixels(0, 0, w, h, gl.RGBA, gl.UNSIGNED_BYTE, data);
        const at = (i, j) => [0, 1, 2].map(k => data[((h - 1 - j) * w + i) * 4 + k]);
        const background = at(2, 2);
        let samples = 0, missed = 0, clear = 0;
        for (let a = 0; a < 8; a++) for (let b = 0; b < 10; b++) {
          const grid = anax3d.gridToWorld(256256, 256000 + 20 + a * 30, 7 + b * 2.2);
          const v = new anax3d.THREE.Vector3(grid.x, grid.y, grid.z).project(camera);
          if (Math.abs(v.x) > 1 || Math.abs(v.y) > 1) continue;
          const i = Math.min(w - 1, Math.floor((v.x + 1) / 2 * w)), j = Math.min(h - 1, Math.floor((1 - v.y) / 2 * h));
          const hit = anax3d.pick((i + 0.5) * renderer.domElement.clientWidth / w, (j + 0.5) * renderer.domElement.clientHeight / h);
          samples++;
          if (!hit || Math.abs(hit[0] - 256256) > 0.2) missed++;
          const c = at(i, j);
          if (c.every((x, k) => Math.abs(x - background[k]) <= 3)) clear++;
        }
        return {samples, missed, clear, background};
      })())`));
      assert.ok(seam.samples >= 60, 'the cliff is in view: ' + JSON.stringify(seam));
      assert.deepEqual([seam.missed, seam.clear], [0, 0], 'no crack at the seam of two levels: the wall is drawn along the whole cliff ' + JSON.stringify(seam));
      // A parent: a coarse tile over two regions (512 m, the renderer's zoom 2) gets walls along its own 512 m border, and its leaves their own.
      await writeParentTileset(folder, {parent: orange, leaves: [green, blue]});
      const parentIndex = JSON.parse(await readFile(join(folder, 'tileset.json'), 'utf8'));
      parentIndex.root.extras = {anaximander: {environment: wallLookName, ocean: {height: 20}}};
      await writeIndex(parentIndex);
      await goto(base + '/3d?reload=1&aerial=off&camera=1000,1000,256,128,500,0,60', "document.body?.dataset.preset === 'custom'");
      await until(async () => await field('allTilesLoaded') === 'true', 'the parent view loaded');
      const parentWalls = await until(async () => { const state = await evaluate('anax3d.skirts'); return state.built === 3 && state; }, 'the parent and its two leaves have walls')
        .catch(async error => { throw new Error(`${error.message}: ${JSON.stringify(await evaluate('[anax3d.skirts, anax3d.stats]'))}`); });
      assert.deepEqual([parentWalls.bottom, parentWalls.dropped], [-120, 0]);
      // Every loaded tile's walls (the parent is loaded but not drawn once its leaves are: the renderer shows the children and takes its scene out of the scene graph).
      const extents = JSON.parse(await evaluate(`JSON.stringify((() => { const out = []; anax3d.tiles.forEachLoadedModel(scene => scene.traverse(m => {
        if (m.isMesh && m.name === 'anax-wall') { m.geometry.computeBoundingBox(); out.push(m.geometry.boundingBox.max.x - m.geometry.boundingBox.min.x); } })); return out.sort((a, b) => a - b); })())`));
      assert.deepEqual(extents, [256, 256, 512], 'the walls span their tile\'s border: the parent\'s 512 m and each leaf\'s 256 m');
      // No later error or warning, and the walls' GL resources go with their tiles: the textures, geometries and shader programs come back to what they were
      // after the tileset is rebuilt three times (the index changed) and the page's own tile cache is churned by a view far away and back.
      const memory = async () => JSON.parse(await evaluate(`(() => { anax3d.bench(2); const m = anax3d.renderer.info.memory; let held = 0;
        anax3d.tiles.forEachLoadedModel(scene => scene.traverse(o => { if (o.isMesh && o.name === 'anax-wall') held++; }));
        return JSON.stringify({textures: m.textures, geometries: m.geometries, programs: anax3d.renderer.info.programs.length, held}); })()`));
      const revisionOf = async () => Number(await field('tilesetRevision'));
      await delay(500);
      const baseline = await memory();
      assert.equal(baseline.held, 3, JSON.stringify(baseline));
      for (let turn = 1; turn <= 3; turn++) {
        const before = await revisionOf();
        await writeIndex({...parentIndex, root: {...parentIndex.root, geometricError: 512 + turn}});
        await until(async () => await revisionOf() > before && await field('allTilesLoaded') === 'true', `the tileset rebuilt (${turn})`, 60000);
        await delay(500);
        assert.deepEqual(await memory(), baseline, `after the tileset was rebuilt (${turn}) the walls' GL resources are as before`);
      }
      await goto(base + '/3d?reload=600&aerial=off&camera=1000,1000,256,128,500,0,60', "document.body?.dataset.preset === 'custom'");
      const wallLater = page.events.slice(wallEvents);
      assert.equal(wallLater.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
      assert.deepEqual(wallLater.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
      console.log(`The 3D page built its own skirt walls (${JSON.stringify(skirts)}; ${seam.samples} stations along a 24 m cliff all read the wall; a parent and two leaves walled; GL memory after three rebuilds ${JSON.stringify(baseline)}), and left the server's skirts out.`);
    }
    // The camera's pose across a reload (owner, 2026-12-16; ADR 0073, amended): the page keeps its pose in this tab's sessionStorage, and a reload brings it back
    // (target, range, heading and pitch). A fresh visit still starts straight down: a different fragment, or the same link opened as a new navigation.
    const reloaded = async () => {
      await until(async () => await evaluate("performance.getEntriesByType('navigation')[0].type === 'reload' && document.body?.dataset.ready === 'true'"), 'the reloaded page', 90000);
      await until(async () => await field('allTilesLoaded') === 'true', 'the reloaded page to load its tiles', 60000);
      await delay(1200); // the restored pose is checked against the ground once the tiles are in
    };
    const poseUrl = '/3d?reload=600#x=256256&y=256128&zoom=-0.25';
    await goto(base + poseUrl, "document.body?.dataset.ready === 'true'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the pose page to load its tiles', 60000);
    await settled();
    assert.equal((await currentView()).pitch, STRAIGHT_DOWN, 'a fresh visit starts straight down');
    await drag([575, 400], [675, 430]);
    await drag([575, 400], [640, 360], 'right', 2);
    await settled();
    const departed = await currentView();
    assert.ok(departed.pitch > STRAIGHT_DOWN + 0.05 && departed.heading !== 0, 'the view was turned and tilted: ' + JSON.stringify(departed));
    // ADR 0076 amended: the address follows the camera once a move settles (400 ms after). The tab's kept pose is checked on its own:
    // the address is put back to the one the page was entered with, as for a reload before the address caught up, and the reload restores the pose
    // from the tab's storage and the address follows it.
    const posedAddress = async label => {
      let address = '';
      await until(async () => { address = await evaluate('location.hash'); return /&z=.*&heading=.*&pitch=/.test(address); }, label)
        .catch(error => { throw new Error(`${error.message}: ${address}`); });
      return address;
    };
    await posedAddress('the address to carry the pose after the move');
    await evaluate(`history.replaceState(history.state, '', '${poseUrl.slice(poseUrl.indexOf('#'))}')`);
    await page.call('Page.reload');
    await reloaded();
    const restored = await currentView();
    const bothAre = (a, b, label) => assert.ok(Math.hypot(a.x - b.x, a.y - b.y) < 0.5 && Math.abs(a.z - b.z) < 2 && Math.abs(a.range / b.range - 1) < 0.01 &&
      Math.abs(a.heading - b.heading) < 1e-3 && Math.abs(a.pitch - b.pitch) < 1e-3, `${label}: ${JSON.stringify([a, b])}`);
    bothAre(restored, departed, 'a reload restores the pose');
    // The page's own address (its fragment with the pose) opened as a new navigation, as a shared link is, comes back to the same view.
    const address = await posedAddress('the address to carry the restored pose');
    await goto(base + '/3d?reload=603' + address, "document.body?.dataset.ready === 'true'");
    await until(async () => await field('allTilesLoaded') === 'true', 'the shared link\'s page to load its tiles', 60000);
    await delay(1200);
    bothAre(await currentView(), departed, 'a shared link with the page\'s address restores the pose');
    // A page that is not a reload, with the same fragment without the pose (the 2D link typed into the tab again), is a fresh visit.
    await goto(base + '/3d?reload=601#x=256256&y=256128&zoom=-0.25', "document.body?.dataset.ready === 'true'");
    assert.deepEqual([(await currentView()).pitch, (await currentView()).heading], [STRAIGHT_DOWN, 0], 'a new navigation to the same link starts straight down');
    // Gesture again, then a reload with another fragment's page: reload the same page but with the fragment changed first (a different link), which is fresh.
    await drag([575, 400], [640, 360], 'right', 2);
    await settled();
    await page.call('Page.navigate', {url: base + '/3d?reload=602#x=256356&y=256128&zoom=-0.25'});
    await until(async () => await evaluate("location.search === '?reload=602' && document.body?.dataset.ready === 'true'"), 'the page with another fragment', 90000);
    assert.deepEqual([(await currentView()).pitch, (await currentView()).heading], [STRAIGHT_DOWN, 0], 'another fragment starts straight down');
    // A stored pose does not outrank a preset: a valid record for this very page is in the tab's storage, and the preset's view is what a reload shows.
    await goto(base + '/3d?reload=600&preset=water-p30', "document.body?.dataset.preset === 'water-p30'");
    await evaluate(`sessionStorage.setItem('anaximander.demo.3d.pose', JSON.stringify({schema: 1, arrival: '', link: 'x',
      pose: {x: 256256, y: 256128, z: 30, heading: 1, pitch: -0.3, range: 300}}))`);
    await page.call('Page.reload');
    await until(async () => await evaluate("performance.getEntriesByType('navigation')[0].type === 'reload' && document.body?.dataset.preset === 'water-p30'"), 'the preset page reloaded', 90000);
    assert.equal(await evaluate('anax3d.getView().pitch'), -Math.PI / 6, 'a preset wins over a stored pose');
    console.log('A reload of the 3D page and its own address as a shared link restored the camera\'s target, range, heading and pitch; a new navigation to a 2D fragment, another fragment and a preset all gave the usual first view.');

    // ADR 0073, amended: the directory, region bounds and labels. These checks use the real layout, with the sidebar.
    await page.call('Page.removeScriptToEvaluateOnNewDocument', {identifier: hideSidebar.identifier});
    const t6Events = page.events.length;
    const details = async regions => writeFile(join(root, 'meta.json'), JSON.stringify({regions, warning: null}));
    const alpha = {x: 1000, y: 1000, name: 'Alpha Isle', online: true, users: 3, rating: 'General'};
    const beta = {x: 1001, y: 1000, name: 'Beta Reef', online: true, users: 0, rating: 'Mature'};
    await details([alpha, beta]);
    // The tileset the checks began with (the earlier checks rewrote it): region 1000 at 20 m, region 1001 at 40 m with a 60 m structure.
    await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: orange, height: 40, structure: magenta}]);
    // Fresh switches: nothing stored, so the defaults (both on) apply.
    await goto(base + '/', "String(document.querySelector('#map-subtitle')?.textContent).includes('regions')");
    await evaluate('localStorage.clear()');
    const t6Url = '/3d?reload=600&regions=1&bounds=on&labels=on';
    await goto(base + t6Url, "document.body?.dataset.ready === 'true'");
    await until(async () => await evaluate("document.querySelector('#region-count').textContent") === '2', 'the directory to list both regions');
    assert.equal(await evaluate("document.querySelector('#goto-form')"), null, 'the Region X, Y box is folded into the search');
    const sizes = await evaluate(`(() => { const a = document.querySelector('aside').getBoundingClientRect(), s = document.querySelector('#stage').getBoundingClientRect();
      return {asideLeft: a.left, asideWidth: a.width, stageLeft: s.left, stageWidth: s.width}; })()`);
    assert.deepEqual([sizes.asideLeft, sizes.asideWidth, sizes.stageLeft, sizes.stageWidth], [0, 320, 320, 830], 'the sidebar is Leaflet\'s 320 px and the canvas takes the rest');
    const rows = () => evaluate("[...document.querySelectorAll('#regions .region')].map(row => row.dataset.key + '|' + row.querySelector('span > span').textContent)");
    await until(async () => (await rows()).length === 2, 'two directory rows');
    assert.deepEqual(await rows(), ['1000,1000|Alpha Isle', '1001,1000|Beta Reef']);
    // Search by name, by coordinates and by a part of either, as Leaflet's does.
    const search = async text => {
      await evaluate(`(() => { const input = document.querySelector('#search'); input.value = ${JSON.stringify(text)}; input.dispatchEvent(new Event('input', {bubbles: true})); })()`);
      await until(async () => await evaluate("document.querySelector('#search-status').textContent") === '', 'the status line to clear');
      await delay(150);
      return (await rows()).map(row => row.split('|')[0]);
    };
    const enter = async text => {
      await search(text);
      await evaluate("document.querySelector('#search-form').requestSubmit()");
      await delay(100);
      return evaluate("document.querySelector('#search-status').textContent");
    };
    assert.deepEqual(await search('beta'), ['1001,1000']);
    assert.deepEqual(await search('  ALPHA  isle'), ['1000,1000']);
    assert.deepEqual(await search('1001, 1000'), ['1001,1000']);
    assert.deepEqual(await search('1000,1000'), ['1000,1000']);
    assert.deepEqual(await search('100'), ['1000,1000', '1001,1000']);
    assert.deepEqual(await search('nothing'), []);
    assert.equal(await evaluate("document.querySelector('#regions .empty').hidden"), false);
    assert.equal(await evaluate("document.querySelector('#region-count').textContent"), '2', 'the count is the directory\'s, not the matches\'');
    assert.equal(await enter('nothing'), 'No region matches.');
    assert.equal(await enter('5, 5'), 'No region at these coordinates.');
    assert.deepEqual(await search(''), ['1000,1000', '1001,1000']);
    // Choosing a region flies to it keeping the heading and pitch, as Leaflet's fit does at zoom 1, and sets the destination the links carry.
    await evaluate('anax3d.setView({heading: 1, pitch: -0.7})');
    await settled();
    assert.equal(await enter('1001, 1000'), '');
    await until(async () => (await evaluate('anax3d.directory')).target?.x === 1001, 'the destination to be set');
    await delay(1300); // the flight takes half a second, and the page settles 250 ms after it
    let flown = await currentView();
    assert.ok(Math.abs(flown.heading - 1) < 1e-6 && Math.abs(flown.pitch + 0.7) < 1e-6, `the heading and pitch are kept: ${JSON.stringify(flown)}`);
    assert.ok(Math.hypot(flown.x - (1001 * 256 + 128), flown.y - (1000 * 256 + 128)) < 15, `the region is in the middle: ${JSON.stringify(flown)}`);
    assert.deepEqual(await evaluate('anax3d.directory.target'), {x: 1001, y: 1000, localX: 128, localY: 128, z: 128});
    const carried = async () => new URLSearchParams(new URL(await evaluate("document.querySelector('#viewer-links a:not([aria-current])').href")).hash.slice(1)).get('destination');
    await until(async () => await carried() === '1001,1000,128,128,128', 'the links to carry the destination');
    assert.equal(await evaluate("document.querySelector('#regions .region.active').dataset.key"), '1001,1000');
    assert.equal(await evaluate("document.querySelector('.region-tag.selected')?.dataset.key"), '1001,1000');
    assert.deepEqual((await evaluate('anax3d.bounds.faces')).filter(face => face.selected).map(face => face.edge).sort(), ['h1001,1000', 'h1001,1001', 'v1001,1000', 'v1002,1000']);
    // Straight down the region is centred exactly, at the zoom Leaflet's fit gives it.
    await evaluate('anax3d.setView({heading: 0, pitch: -Math.PI / 2, x: 1000 * 256 + 128, y: 1000 * 256 + 128})');
    await settled();
    assert.equal(await enter('beta reef'), '', 'an exact name');
    await delay(1300);
    flown = await currentView();
    assert.ok(Math.hypot(flown.x - (1001 * 256 + 128), flown.y - (1000 * 256 + 128)) < 1, `straight down it is centred: ${JSON.stringify(flown)}`);
    const fit = await evaluate(`import('/view3d-logic.js').then(logic => { const stage = document.querySelector('#stage'), shape = {width: stage.clientWidth, height: stage.clientHeight,
      heightPx: stage.clientHeight, fovy: anax3d.fovy}; return {zoom: logic.zoomForRange(anax3d.getView().range, shape), expected: logic.defaultFit({west: 1001 * 256, south: 1000 * 256, east: 1002 * 256,
      north: 1001 * 256}, shape, 1).zoom}; })`);
    assert.ok(fit.zoom <= 1 + 1e-6 && Math.abs(fit.zoom - fit.expected) < 0.05, `the zoom is the fit's: ${JSON.stringify(fit)}`);
    assert.equal(await enter('alpha isle'), '');
    await delay(1300);
    assert.ok(Math.hypot((await currentView()).x - (1000 * 256 + 128), (await currentView()).y - (1000 * 256 + 128)) < 1);
    // The list's keys: arrows move between rows, Home and End go to the ends, and the focused row is the one a key acts on.
    await search('');
    await evaluate("document.querySelector('#regions .region').focus()");
    const focused = () => evaluate('document.activeElement?.dataset?.key ?? null');
    assert.equal(await focused(), '1000,1000');
    await key('ArrowDown');
    assert.equal(await focused(), '1001,1000');
    await key('ArrowDown');
    assert.equal(await focused(), '1001,1000', 'the last row stays');
    await key('ArrowUp');
    assert.equal(await focused(), '1000,1000');
    await key('End');
    assert.equal(await focused(), '1001,1000');
    await key('Home');
    assert.equal(await focused(), '1000,1000');
    await evaluate('document.activeElement.blur()');

    // Bounds: four faces a region, the shared edge once, vertical only (no top), in the GPU's own triangles.
    const bounds = await evaluate('(() => { const {inspect, ...rest} = anax3d.bounds; return {...rest, gpu: inspect()}; })()');
    assert.equal(bounds.on, true);
    assert.equal(bounds.faces.length, 7, 'two squares side by side: 4 + 4 - 1 shared');
    assert.equal(bounds.gpu.triangles, 14);
    assert.equal(bounds.gpu.horizontal, 0, 'no triangle faces up or down: the boxes have no top');
    const heights = Object.fromEntries(bounds.faces.map(face => [face.edge, [face.bottom, face.top]]));
    assert.deepEqual(heights['h1000,1000'], [0, 30], 'region 1000\'s box: the floor to 30 m above its water');
    assert.deepEqual(heights['h1001,1000'], [0, 60], 'region 1001\'s box reaches the top of its structure');
    assert.deepEqual(heights['v1001,1000'], [0, 60], 'the shared face spans both');
    assert.deepEqual([bounds.gpu.low[2], bounds.gpu.high[2]], [0, 60]);
    // They are drawn: from beside the south edge at 20 m, the faces lighten the picture, and the switch and the API take them away again and back exactly.
    await goto(base + t6Url + '&camera=1000,999,128,200,20,0,5', "document.body?.dataset.preset === 'custom'");
    await until(async () => await field('allTilesLoaded') === 'true', 'tiles for the bounds view', 60000);
    await settled();
    await until(async () => (await evaluate('anax3d.bounds')).faces.length === 7, 'the faces');
    const shot = async () => { const taken = await page.call('Page.captureScreenshot', {format: 'png'}); return taken.data; };
    const compare = (a, b) => evaluate(`(async () => {
      const decode = async base64 => { const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob(base64), c => c.charCodeAt(0))], {type: 'image/png'}));
        const canvas = new OffscreenCanvas(bitmap.width, bitmap.height), context = canvas.getContext('2d'); context.drawImage(bitmap, 0, 0); return context.getImageData(320, 88, bitmap.width - 320, bitmap.height - 88 - 44).data; };
      const [x, y] = [await decode(${JSON.stringify(a)}), await decode(${JSON.stringify(b)})];
      let changed = 0, lighter = 0;
      for (let i = 0; i < x.length; i += 4) {
        const d = [0, 1, 2].map(k => x[i + k] - y[i + k]);
        if (Math.max(...d.map(Math.abs)) > 4) { changed++; if (d[0] + d[1] + d[2] > 0) lighter++; }
      }
      return {changed, lighter, total: x.length / 4};
    })()`);
    await delay(300);
    const withBounds = await shot();
    await evaluate('anax3d.setBounds(false)');
    await delay(500);
    assert.equal((await evaluate('anax3d.bounds')).on, false);
    const withoutBounds = await shot();
    await evaluate('anax3d.setBounds(true)');
    await delay(500);
    const again = await shot();
    const faces = await compare(withBounds, withoutBounds);
    assert.ok(faces.changed > 2000 && faces.lighter > 0.95 * faces.changed, `the faces lighten the picture where they stand: ${JSON.stringify(faces)}`);
    assert.ok((await compare(withBounds, again)).changed < 30, 'and the same frame comes back with them on');

    // Labels: a tag per region, hidden when they would overlap, fading with distance, and following the metadata's changes.
    const lookDown = range => evaluate(`anax3d.setView({x: 1001 * 256, y: 1000 * 256 + 128, z: 10, heading: 0, pitch: -Math.PI / 2, range: ${range}})`);
    const labelState = () => evaluate('JSON.stringify(anax3d.labels)').then(JSON.parse);
    await lookDown(900);
    await until(async () => (await labelState()).shown.length === 2, 'both labels at 900 m');
    let labels = await labelState();
    assert.deepEqual(labels.shown.map(tag => tag.opacity), [1, 1], 'opaque within 1.5 km');
    assert.deepEqual(await evaluate("[...document.querySelectorAll('.region-tag.shown')].map(tag => tag.textContent).sort()"),
      ['Alpha Isle1000, 1000 · (3 - General)', 'Beta Reef1001, 1000 · (0 - Mature)']);
    // Each tag floats over its region: the screen position is the region's centre, raised by its height.
    const place = await evaluate(`import('/view3d-controls.js').then(c => { const view = anax3d.getView(), stage = document.querySelector('#stage');
      const at = c.projectToScreen(view, {width: stage.clientWidth, height: stage.clientHeight, fovy: anax3d.fovy}, [1001 * 256 + 128, 1000 * 256 + 128, 72]);
      const tag = document.querySelector('.region-tag[data-key="1001,1000"]').getBoundingClientRect(), box = stage.getBoundingClientRect();
      return {anchor: [at.x, at.y], tag: [tag.left + tag.width / 2 - box.left, tag.bottom - box.top]}; })`);
    assert.ok(Math.abs(place.tag[0] - place.anchor[0]) < 1.5 && Math.abs(place.anchor[1] - 6 - place.tag[1]) < 1.5, `the tag is centred over its region, its pointer on the anchor: ${JSON.stringify(place)}`);
    // Overlap: from 2.4 km the two tags are about 60 px apart, so only the nearer shows, and fainter with the distance.
    await lookDown(2400);
    await until(async () => (await labelState()).shown.length === 1, 'one label at 2.4 km');
    labels = await labelState();
    assert.deepEqual(labels.shown.map(tag => tag.key), ['1001,1000'], 'the nearer tag (the taller box) wins');
    assert.ok(labels.shown[0].opacity > 0.40 && labels.shown[0].opacity < 0.48, `faded by distance: ${labels.shown[0].opacity}`);
    assert.deepEqual(labels.hidden, [{key: '1000,1000', reason: 'overlap'}]);
    assert.equal(await evaluate("document.querySelector('.region-tag[data-key=\"1000,1000\"]').dataset.hidden"), 'overlap');
    // A hidden tag keeps its visibility for the 150 ms it fades out.
    await until(async () => await evaluate("getComputedStyle(document.querySelector('.region-tag[data-key=\"1000,1000\"]')).visibility") === 'hidden', 'the hidden tag to finish fading');
    assert.ok(Math.abs(Number(await evaluate("document.querySelector('.region-tag.shown').style.opacity")) - labels.shown[0].opacity) < 0.002);
    await lookDown(1800);
    await until(async () => { const l = await labelState(); return l.shown.length === 1 && l.shown[0].opacity > 0.78; }, 'a fainter tag at 1.8 km');
    assert.ok((await labelState()).shown[0].opacity < 0.9);
    // Beyond 3 km none show.
    await lookDown(3200);
    await until(async () => (await labelState()).shown.length === 0, 'no labels at 3.2 km');
    assert.deepEqual((await labelState()).hidden.map(tag => tag.reason), ['far', 'far']);
    // The tags follow the metadata poll (every second here): a region going offline, its users and rating, a new name.
    await lookDown(900);
    await until(async () => (await labelState()).shown.length === 2, 'both labels again');
    await details([alpha, {...beta, online: false, users: 7, rating: 'Adult'}]);
    const tagText = key => evaluate(`document.querySelector('.region-tag[data-key="${key}"]')?.textContent`);
    await until(async () => String(await tagText('1001,1000')).includes('(offline)'), 'the label to follow the region going offline', 20000);
    assert.equal(await tagText('1001,1000'), 'Beta Reef (offline)1001, 1000 · (7 - Adult)');
    assert.equal(await evaluate("document.querySelector('.region-tag[data-key=\"1001,1000\"]').classList.contains('offline')"), true);
    assert.deepEqual((await rows())[1], '1001,1000|Beta Reef (offline)', 'and so does the directory');
    await details([alpha, {...beta, name: 'Beta Atoll', online: true, users: 1}]);
    await until(async () => String(await tagText('1001,1000')).startsWith('Beta Atoll'), 'the label to follow a rename', 20000);
    assert.equal(await tagText('1001,1000'), 'Beta Atoll1001, 1000 · (1 - Mature)');
    assert.deepEqual(await search('atoll'), ['1001,1000'], 'the search follows too');

    // The switches are shared with the Leaflet viewer through local storage: a change here shows there, and the reverse.
    await search('');
    assert.deepEqual(await evaluate("[document.querySelector('#grid-toggle').checked, document.querySelector('#labels-toggle').checked]"), [true, true]);
    await evaluate("document.querySelector('#labels-toggle').click()");
    await until(async () => (await labelState()).requested === false, 'the labels switch to take effect');
    assert.equal(await evaluate("localStorage.getItem('anaximander.demo.layer.labels')"), 'false');
    assert.equal(await evaluate("document.querySelectorAll('.region-tag.shown').length"), 0);
    assert.equal((await evaluate('anax3d.bounds')).on, true, 'the bounds are a switch of their own');
    await goto(base + '/', "String(document.querySelector('#map-subtitle')?.textContent).includes('regions')");
    await until(async () => await evaluate("document.querySelectorAll('.leaflet-container').length") === 1, 'Leaflet');
    assert.deepEqual(await evaluate("[document.querySelector('#grid-toggle').checked, document.querySelector('#labels-toggle').checked]"), [true, false], 'Leaflet shows the 3D page\'s switch');
    assert.equal(await evaluate("document.querySelectorAll('.region-label').length"), 0);
    await evaluate("document.querySelector('#grid-toggle').click()");
    await evaluate("document.querySelector('#labels-toggle').click()");
    await until(async () => await evaluate("document.querySelectorAll('.region-label').length") === 2, 'Leaflet\'s labels with the switch on');
    await goto(base + t6Url, "document.body?.dataset.ready === 'true'");
    assert.deepEqual(await evaluate("[document.querySelector('#grid-toggle').checked, document.querySelector('#labels-toggle').checked]"), [false, true], 'the 3D page shows Leaflet\'s switches');
    await until(async () => (await labelState()).shown.length > 0, 'the labels, on again');
    assert.deepEqual(await evaluate('(() => { const {on, requested, faces} = anax3d.bounds; return [on, requested, faces.length]; })()'), [false, false, 7],
      'the bounds are off by Leaflet\'s switch, though built');
    // The URL's pin beats a switch that is on, and the API has its say too.
    await evaluate("localStorage.clear()");
    await goto(base + '/3d?reload=600&regions=1&bounds=off&labels=off', "document.body?.dataset.ready === 'true'");
    assert.deepEqual(await evaluate('(() => [anax3d.bounds.requested, anax3d.labels.requested, document.querySelector("#grid-toggle").checked])()'), [false, false, true],
      '?bounds=off and ?labels=off pin the overlays off while their switches stay on');
    await goto(base + t6Url, "document.body?.dataset.ready === 'true'");
    await evaluate('anax3d.setLabels(false)');
    assert.equal((await labelState()).requested, false);
    await evaluate('anax3d.setLabels(true)');
    assert.equal((await labelState()).requested, true);

    // A flight is part of the pose a reload restores (ADR 0073, amended).
    await evaluate('anax3d.setView({heading: 0.4, pitch: -0.9})');
    await settled();
    assert.equal(await enter('beta atoll'), '');
    await delay(1300);
    const afterFlight = await currentView();
    await page.call('Page.reload');
    await reloaded();
    bothAre(await currentView(), afterFlight, 'a reload after a flight restores the pose');
    await until(async () => (await evaluate('anax3d.directory')).regions === 2, 'the directory after the reload');
    await evaluate('localStorage.clear()');

    // Terrain hides a tag whose anchor is behind it, structures and water do not, and a clear view shows it again. Region 1000 is flat at 20 m (its tag's
    // anchor is 32 m) and 1001 a ramp up to 100 m at its north edge. From the east of 1001, 40 m up and looking west across it, the ridge stands in front of
    // 1000's tag; from straight above it does not.
    const sightWest = {x: 1001 * 256 + 128, y: 1000 * 256 + 240, z: 30, heading: 3 * Math.PI / 2, pitch: -0.05, range: 200};
    const tag1000 = key => evaluate(`(() => { const t = document.querySelector('.region-tag[data-key="${key}"]');
      return t && {hidden: t.dataset.hidden ?? null, shown: t.classList.contains('shown'), visibility: getComputedStyle(t).visibility, opacity: t.style.opacity}; })()`);
    const seeTags = async (rows, view, label) => {
      await writeTileset(folder, rows);
      await goto(base + t6Url, "document.body?.dataset.ready === 'true'");
      await until(async () => await field('allTilesLoaded') === 'true', `tiles for ${label}`, 60000);
      await evaluate(`anax3d.setView(${JSON.stringify(view)})`);
      await settled();
    };
    await seeTags([{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: orange, height: 100}], sightWest, 'the ridge');
    await until(async () => (await labelState()).hidden.some(tag => tag.key === '1000,1000' && tag.reason === 'occluded'), 'the tag behind the ridge to hide');
    let behindRidge = await labelState();
    assert.ok(behindRidge.clearances['1000,1000'] < -20, `terrain stands well above the sight line: ${behindRidge.clearances['1000,1000']}`);
    assert.equal((await tag1000('1000,1000')).hidden, 'occluded');
    assert.equal(behindRidge.shown.some(tag => tag.key === '1000,1000'), false);
    await until(async () => (await tag1000('1000,1000')).visibility === 'hidden', 'the hidden tag to finish fading');
    assert.equal(await evaluate("getComputedStyle(document.querySelector('.region-tag')).transitionDuration.split(', ')[0]"), '0.15s', 'a tag fades over 150 ms');
    assert.equal(await evaluate("getComputedStyle(document.querySelector('.region-tag')).transitionProperty.split(', ')[0]"), 'opacity');
    await lookDown(900);
    await until(async () => (await labelState()).shown.some(tag => tag.key === '1000,1000'), 'the tag to show from above the ridge');
    assert.equal((await tag1000('1000,1000')).hidden, null);
    assert.ok((await labelState()).clearances['1000,1000'] > 0);
    const comes = (await labelState()).shown.find(tag => tag.key === '1000,1000');
    assert.ok(comes.opacity > 0.3, `faded in by the distance rule only: ${comes.opacity}`);
    await until(async () => Math.abs(Number((await tag1000('1000,1000')).opacity) - comes.opacity) < 0.002, 'its opacity to be written (it fades in over 150 ms)');
    await evaluate(`anax3d.setView(${JSON.stringify(sightWest)})`);
    await until(async () => (await tag1000('1000,1000')).hidden === 'occluded', 'the tag to hide again from the low view');
    // A structure in the way does not hide it: the same view with 1001 flat at 20 m and the 60 m block in its middle, which the sight line passes through.
    await seeTags([{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: orange, height: 20, structure: magenta}], sightWest, 'the structure');
    await until(async () => (await labelState()).shown.some(tag => tag.key === '1000,1000'), 'the tag behind a structure to show');
    assert.equal((await tag1000('1000,1000')).hidden, null);
    assert.ok((await labelState()).clearances['1000,1000'] > 5, 'the sight line clears the terrain');
    // The labels switched off ask nothing: the tags go and no verdict is kept.
    await evaluate('anax3d.setLabels(false)');
    assert.deepEqual((await labelState()).clearances, {});
    await evaluate('anax3d.setLabels(true)');
    await writeTileset(folder, [{x: 1000, y: 1000, color: green, height: 20}, {x: 1001, y: 1000, color: orange, height: 40, structure: magenta}]);
    const t6Later = page.events.slice(t6Events);
    assert.equal(t6Later.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    assert.deepEqual(t6Later.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
    console.log('The 3D page has Leaflet\'s directory (search by name and X, Y, the list keys, a flight that keeps heading and pitch and sets the destination the links carry), ' +
      'hatched region bounds with four vertical faces a box and no top, and name-tag labels that hide on overlap, fade with distance, hide behind terrain (not structures) and follow a status change; ' +
      'the layer switches are shared with Leaflet both ways, and a reload after a flight restored the pose.');

    // /3d?stats shows the frame-time readout; without it nothing is created and the module is not even fetched.
    const t7Events = page.events.length;
    await goto(base + '/3d?reload=600&regions=1', "document.body?.dataset.ready === 'true'");
    await delay(600);
    assert.equal(await evaluate("document.querySelector('.stats-overlay')"), null, 'no readout without ?stats');
    assert.equal(await evaluate("document.body.dataset.statsMedian"), undefined);
    assert.equal(responses().some(response => response.url.includes('view3d-stats.js')), false, 'the readout\'s module is not fetched without ?stats');
    await goto(base + '/3d?reload=600&regions=1&stats=8', "document.body?.dataset.ready === 'true'");
    await until(async () => await evaluate("document.querySelector('.stats-overlay') !== null"), 'the readout');
    await evaluate(`(async () => { for (let i = 0; i < 10; i++) { anax3d.requestRender(); await new Promise(done => requestAnimationFrame(done)); } })()`);
    await until(async () => /ms median/.test(await evaluate("document.querySelector('.stats-overlay').textContent")), 'the median frame time', 30000);
    const readout = await evaluate("document.querySelector('.stats-overlay').textContent");
    assert.match(readout, /^frame: [\d.]+ ms median \(\d+ fps\), last \d+\nreflections: off\ntiles: \d+ loaded\nGL: \d+ textures, \d+ geometries/, readout);
    assert.ok(Number(await field('statsMedian')) > 0, 'the median is also on the body');
    assert.equal(await evaluate("getComputedStyle(document.querySelector('.stats-overlay')).pointerEvents"), 'none', 'the readout does not take the pointer');
    assert.equal(responses().some(response => response.url.includes('view3d-stats.js') && response.status === 200), true);
    const t7Later = page.events.slice(t7Events);
    assert.equal(t7Later.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
    assert.deepEqual(t7Later.filter(event => event.method === 'Log.entryAdded' && ['error', 'warning'].includes(event.params.entry.level)).map(event => event.params.entry.text), []);
    console.log('The frame-time readout (/3d?stats) showed a median frame time, the tier, the tiles and the GL counts, and is absent (and its module not fetched) without the parameter.');

    console.log('The 3D page loaded a tileset with a two-content node (terrain and structures), drew its region tiles in software WebGL, took the Google Maps gestures ' +
      '(grab-pan, right-drag and Ctrl-drag rotate and tilt, the pitch clamp, wheel and pinch zoom toward the cursor, double-click, keys, touch, the compass and tilt buttons, the distance and ground limits), linked positions both ways with the 2D viewers (straight down, the same centre and ground scale, the same zoom on the way back), rebuilt its tileset after the index changed and both superseded ' +
      'contents were removed, drew a coarse parent before its held-back leaves, with a load indicator that showed and then cleared, ' +
      'and read a look file, with a strict Content-Security-Policy and no failed request.');
  } catch (error) {
    // What the browser reported is read here, while Chrome and its page are still up (the finally below closes them).
    context.evidence = await gatherEvidence(context).catch(() => ({distress: [], pageErrors: []}));
    throw error;
  } finally {
    page?.close();
    await stop(gl);
  }
}

// What the browser reported during a failed attempt, for `classify`: Chrome's lost-GPU lines, lost contexts and crashes in the page's own
// event log, a connection that closed or a Chrome that exited, the page's own errors since its last navigation, and (when the page still
// answers) whether its WebGL context is lost right now.
async function gatherEvidence(context) {
  const distress = [...context.distress], pageErrors = [];
  const page = context.page;
  if (context.chrome && (context.chrome.exitCode !== null || context.chrome.signalCode !== null)) {
    distress.push(`Chrome exited (${context.chrome.signalCode ?? context.chrome.exitCode})`);
  }
  if (page) {
    if (page.closed) distress.push('Chrome connection closed');
    page.events.forEach((event, index) => {
      const text = event.method === 'Inspector.targetCrashed' ? 'Inspector.targetCrashed'
        : event.method === 'Log.entryAdded' ? event.params.entry.text
        : event.method === 'Runtime.consoleAPICalled' ? event.params.args.map(arg => arg.value ?? arg.description ?? '').join(' ')
        : event.method === 'Runtime.exceptionThrown' ? JSON.stringify(event.params.exceptionDetails)
        : null;
      if (text === null) return;
      if (signOf(text)) distress.push(text);
      else if (index >= (context.navigated ?? 0) && (event.method === 'Runtime.exceptionThrown' || event.params.entry?.level === 'error')) pageErrors.push(text);
    });
    if (!page.closed) {
      try {
        const lost = await page.call('Runtime.evaluate', {expression: "typeof anax3d !== 'undefined' && !!anax3d.renderer && anax3d.renderer.getContext().isContextLost()", returnByValue: true}, 5000);
        if (lost.result?.value === true) distress.push('WebGL context lost (isContextLost() is true)');
      } catch (error) { distress.push(error.message); }
    }
  }
  return {distress, pageErrors};
}

// The 3D check, retried on a fresh Chrome, server and folder when (and only when) it fails for the machine's reasons. Each attempt is the
// smallest unit that is sound to repeat: the blocks share the page's state and the tileset on disk, which earlier blocks build, so a block
// cannot be re-run alone. An assertion failure, or any failure with no sign of the machine in it, is thrown at once, unchanged.
const maxRetries = Math.max(0, Number(process.env.ANAX_DEMO_BROWSER_RETRIES ?? 2));
const retriesTaken = [];
let attemptsMade = 0;
async function check3d() {
  for (let attempt = 1; ; attempt++) {
    attemptsMade = attempt;
    const dir = join(workspace, 'attempt' + attempt);
    const context = {distress: [], page: null, chrome: null, navigated: 0};
    const started = Date.now();
    try {
      await check3dAttempt(dir, context);
      return;
    } catch (error) {
      // Failures before Chrome was up (the server, the tileset) have no browser evidence; none of the browser's signs is then claimed.
      const evidence = context.evidence ?? {distress: [...context.distress], pageErrors: []};
      const verdict = classify(error, evidence);
      const seconds = Math.round((Date.now() - started) / 1000);
      if (!verdict.infrastructure) {
        console.log(`[3d] attempt ${attempt} failed after ${seconds} s and is not retried: ${verdict.cause === 'assertion' ? 'an assertion failed' : 'not an infrastructure failure (' + verdict.cause + ')'}.`);
        // Said, not acted on: an assertion is never retried, but a lost GPU can make one fail (a drawn view with no pixels), and the reader should know.
        if (evidence.distress.length > 0) console.log(`[3d] note: the browser reported a lost GPU, context or browser during this attempt (${firstLineOf(evidence.distress[0])}), so this failure may be its consequence; run the check again.`);
        throw error;
      }
      retriesTaken.push({attempt, cause: verdict.cause, detail: verdict.detail, seconds});
      if (attempt > maxRetries) {
        console.log(`[3d] attempt ${attempt} failed after ${seconds} s with an infrastructure failure (${verdict.cause}: ${verdict.detail}) and the ${maxRetries} retries are used up.`);
        throw error;
      }
      console.log(`[3d] INFRASTRUCTURE RETRY ${attempt} of ${maxRetries}: attempt ${attempt} failed after ${seconds} s (${verdict.cause}: ${verdict.detail}); ` +
        'repeating the whole 3D check on a fresh Chrome and server.');
      if (!keepTemp()) await rm(dir, {recursive: true, force: true, maxRetries: 5});
    } finally {
      timeScale = 1;
    }
  }
}
const firstLineOf = text => String(text).split('\n')[0].slice(0, 160);
const retrySummary = () => attemptsMade === 0 ? '' : retriesTaken.length === 0 ? 'The 3D check needed no infrastructure retries.'
  : `The 3D check took ${retriesTaken.length} infrastructure retr${retriesTaken.length === 1 ? 'y' : 'ies'}: ${retriesTaken.map(r => `attempt ${r.attempt} (${r.cause}, ${r.seconds} s)`).join('; ')}.`;

if (process.argv.includes('--only-3d')) {
  // Development shortcut: just the 3D page checks, without the 2D suite.
  try { await check3d(); } finally {
    if (retrySummary()) console.log(retrySummary());
    await stopAll();
    await guard.release();
  }
  process.exit(0);
}

const chrome = child(process.env.ANAX_DEMO_CHROME || 'google-chrome', [
  '--headless', '--disable-gpu', '--no-first-run', '--disable-background-networking',
  '--disable-component-update', '--disable-default-apps', '--remote-debugging-port=0',
  '--user-data-dir=' + join(workspace, 'chrome'), 'about:blank',
]);
let tab, browser;
try {
  const port = await until(async () => {
    try { return (await readFile(join(workspace, 'chrome', 'DevToolsActivePort'), 'utf8')).split('\n')[0]; }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
  }, 'Chrome');
  const devtools = 'http://127.0.0.1:' + port;
  const list = () => fetch(devtools + '/json/list').then(response => response.json());
  const version = await fetch(devtools + '/json/version').then(response => response.json());
  browser = await channel(version.webSocketDebuggerUrl);
  const first = (await list()).find(target => target.type === 'page');
  tab = await channel(first.webSocketDebuggerUrl);
  await tab.call('Runtime.enable');
  await tab.call('Network.enable');

  async function js(expression, session = tab) {
    const result = await session.call('Runtime.evaluate', {expression, returnByValue: true, awaitPromise: true});
    if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
    return result.result.value;
  }
  const find = selector => 'document.querySelector(' + JSON.stringify(selector) + ')';
  const read = (selector, prop = 'textContent', session = tab) => js(find(selector) + '?.' + prop, session);
  const click = selector => js(find(selector) + '.click()');
  const live = () => until(async () => await read('#live-status') === 'Live', 'live subscriber');
  const navigate = async url => {
    await tab.call('Page.navigate', {url});
    const expected = new URL(url).href;
    await until(async () => await js('location.href') === expected &&
      String(await read('#map-subtitle')).includes('regions'), url);
  };
  const switchLink = '#viewer-links a:not([aria-current])';
  const camera = (selector, session) => read(selector, 'href', session).then(href => new URL(href).hash);
  async function checkRapidLeafletZoomOut() {
    const peak = await js(`(() => {
      const prototype = L.GridLayer.prototype;
      const tileRange = prototype._pxBoundsToTileRange;
      let peak = 0;
      // Fail before queuing tiles if the viewer regresses to shrinking its canvases.
      prototype._pxBoundsToTileRange = function(bounds) {
        const range = tileRange.call(this, bounds);
        const count = (range.max.x - range.min.x + 1) * (range.max.y - range.min.y + 1);
        peak = Math.max(peak, count);
        if (count > 128) throw Error('Excessive Leaflet tile allocation: ' + count);
        return range;
      };
      try {
        const map = document.querySelector('#map');
        const rect = map.getBoundingClientRect();
        for (let i = 0; i < 80; i++) map.dispatchEvent(new WheelEvent('wheel', {
          bubbles: true, cancelable: true, deltaY: 40,
          clientX: rect.left + rect.width / 2, clientY: rect.top + rect.height / 2,
        }));
      } finally {
        prototype._pxBoundsToTileRange = tileRange;
      }
      return peak;
    })()`);
    assert.ok(peak > 0 && peak <= 36, `Peak tile range during zoom-out: ${peak}`);
    const zoom = async () => Number(new URLSearchParams((await camera(switchLink)).slice(1)).get('zoom'));
    assert.equal(await zoom(), -10);
    assert.ok(await js("document.querySelectorAll('#map .leaflet-tile').length < 128"));
    await click('#fit');
    assert.ok(await zoom() > -10);
    return peak;
  }
  const status = () => js(`(() => {
    const canvas = ${find('#activity')};
    if (canvas.hidden) return null;
    const {data} = canvas.getContext('2d').getImageData(0, 0, canvas.width, canvas.height);
    let people = 0, bots = 0, hash = 0, activity = 0;
    for (let i = 0; i < data.length; i += 4) {
      if (data[i + 3]) activity++;
      if (data[i] === 150 && data[i + 1] === 235 && data[i + 2] === 107 && data[i + 3] === 255) {
        people++; hash += i;
      }
      if (data[i] === 245 && data[i + 1] === 164 && data[i + 2] === 177 && data[i + 3] === 255) bots++;
    }
    return {people, bots, hash, activity};
  })()`);

  if (process.argv.includes('--sprites')) {
    let renderStarts;
    const demo = child('python3', ['eng/demo.py', '--sample', '--live', '--sprites', '--port', '0'], line => {
      const match = /^ANAX_SPRITE_RENDER_STARTS=(\d+)$/.exec(line);
      if (match) renderStarts = Number(match[1]);
    });
    const base = await ready(demo, 'Map demo: ');
    const settings = await fetch(base + '/api/demo').then(response => response.json());
    assert.equal(new URL(settings.live.sprites).pathname, '/live/v1/sprites');
    assert.deepEqual(Object.keys(settings.live).sort(), ['focus', 'sprites', 'synthetic', 'url']);
    const resolution = (deviceScaleFactor) => tab.call('Emulation.setDeviceMetricsOverride',
      {width: 1150, height: 850, deviceScaleFactor, mobile: false});
    await resolution(1);
    await navigate(base);
    await js(`(() => {
      const draw = CanvasRenderingContext2D.prototype.drawImage;
      window.renderedSprites = [];
      CanvasRenderingContext2D.prototype.drawImage = function(image, x, y, w, h) {
        if (this.canvas.id === 'activity' && typeof OffscreenCanvas === 'function' && image instanceof OffscreenCanvas) {
          window.spriteShadows = (window.spriteShadows || 0) + 1;
          window.shadowAlpha = this.globalAlpha;
        }
        if (this.canvas.id === 'activity' && image instanceof ImageBitmap) {
          const {a, b} = this.getTransform();
          const point = {width: image.width, height: image.height, x, y, w, h, yaw: Math.atan2(b, a)};
          if (JSON.stringify(point) !== JSON.stringify(window.renderedSprites.at(-1))) window.renderedSprites.push(point);
          if (window.renderedSprites.length > 500) window.renderedSprites.shift();
        }
        return draw.apply(this, arguments);
      };
    })()`);
    await live();
    await click('#show-live');
    const sprite = () => js('window.renderedSprites.find(p => p.width === 8 && p.height === 12)');
    const truck = await until(sprite, 'server-rendered truck in the Leaflet canvas', 80000);
    assert.ok(Math.abs(-truck.x / truck.w - .40625) < .001);
    assert.ok(Math.abs(-truck.y / truck.h - 7 / 12) < .001);
    await until(() => js('window.spriteShadows > 0'), 'a ground shadow under the server sprite');
    const shadowAlpha = await js('window.shadowAlpha');
    assert.ok(shadowAlpha > 0 && shadowAlpha < 1, `the ground shadow darkens without blacking out (${shadowAlpha})`);
    await until(() => js(`window.renderedSprites.some(p => p.width === 8 && p.height === 12 &&
      Math.abs(p.yaw - ${truck.yaw}) > .15)`), 'server sprite rotates independently of its raster', 25000);
    await resolution(2);
    await click('#zoom-in');
    await until(() => js(`window.renderedSprites.some(p => p.width === 8 && p.height === 12 && p.w > ${truck.w})`),
      'zoom magnifies the same sprite pixels');
    const requests = tab.events.filter(event => event.method === 'Network.responseReceived' &&
      event.params.response.url.startsWith(settings.live.sprites + '/'));
    const readySprite = requests.find(event => event.params.response.status === 200)?.params.response;
    assert.equal(readySprite?.mimeType, 'image/png');
    assert.equal(await fetch(readySprite.url).then(response => response.headers.get('Cache-Control')), 'no-store');
    await navigate(base + '/classic');
    await live();
    assert.equal(await read('#activity-label'), 'People');
    await stop(demo);
    await assert.rejects(fetch(readySprite.url));
    assert.ok(renderStarts > 0, 'Anax reported actual render starts on shutdown');
    console.log(`Leaflet drew an Anax-rendered 8 × 12 px truck with its off-center pivot and ground shadow, changed yaw, and reused its source dimensions at higher zoom and display density. Anax started ${renderStarts} sprite renders during the run.`);
  }

  const demo = child('python3', ['eng/demo.py', '--sample', '--live', '--port', '0']);
  const base = await ready(demo, 'Map demo: ');
  const {live: source} = await fetch(base + '/api/demo').then(response => response.json());
  assert.equal(source.synthetic, true);
  await tab.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 850, deviceScaleFactor: 1, mobile: false});
  await navigate(base);
  const liveZoomTiles = await checkRapidLeafletZoomOut();
  await js(`(() => {
    const context = CanvasRenderingContext2D.prototype;
    const drawImage = context.drawImage;
    window.syntheticSprites = {};
    context.drawImage = function(image, ...args) {
      if (this.canvas.id === 'activity' && image.width <= 64) {
        const id = image.width + 'x' + image.height;
        (window.syntheticSprites[id] ??= new Set()).add(Math.round(this.getTransform().b * 100));
      }
      return drawImage.call(this, image, ...args);
    };
  })()`);
  await live();
  await click('#show-live');
  await until(() => js("syntheticSprites['10x10']?.size > 1 && syntheticSprites['8x16']?.size > 1"),
    'native-density crate and truck rotating');
  const regionListBefore = await read('#regions');
  await until(async () => await read('#regions') !== regionListBefore, 'synthetic region status or count change');
  await click('.region[data-key="1000,1001"]');
  await js(`const altitude = ${find('#local-z')}; altitude.value = 375; altitude.dispatchEvent(new Event('input'));`);
  const saved = await camera(switchLink);
  assert.match(saved, /destination=1000%2C1001%2C128%2C128%2C375/);
  assert.match(await read('#handoff-status'), /sample/i);

  const layerControls = ['#grid-toggle', '#labels-toggle', '#activity-toggle'];
  const layers = session => Promise.all(layerControls.map(selector => read(selector, 'checked', session)));
  assert.deepEqual(await layers(tab), [true, true, true]);
  for (const selector of layerControls) await click(selector);

  // An ordinary viewer link opens at the same location in an independent tab.
  const other = await browser.call('Target.createTarget', {url: await read(switchLink, 'href')});
  const opened = await until(async () => (await list()).find(target => target.id === other.targetId), 'second viewer tab');
  const second = await channel(opened.webSocketDebuggerUrl);
  try {
    await second.call('Emulation.setDeviceMetricsOverride', {width: 1150, height: 850, deviceScaleFactor: 1, mobile: false});
    await until(async () => await read('#local-z', 'value', second) === '375', 'destination in new tab');
    assert.equal(saved, await camera(switchLink, second));
    assert.equal(await js('typeof window.L', second), 'undefined');
    assert.equal(await read('#activity-toggle', 'checked', second), false);
    assert.equal(await js(`['.layers', '#show-live', '#fit', '.live-legend', '.map-footer'].every(selector =>
      !document.querySelector(selector).getClientRects().length)`, second), true);
    await click('#grid-toggle');
    await click('#labels-toggle');
    await js(find('#activity-toggle') + '.click()', second);
    await until(() => read('#activity-toggle', 'checked'), 'activity setting to sync to Leaflet');
    await until(() => js('document.hidden'), 'the original tab to become hidden');
  } finally {
    second.close();
    await browser.call('Target.closeTarget', {targetId: other.targetId});
  }
  await until(async () => !await js('document.hidden'), 'the original tab to resume');
  await live();

  await click(switchLink);
  await until(() => js("location.pathname === '/classic'"), 'Classic route');
  await live();
  assert.equal(saved, await camera(switchLink));
  assert.equal(await read('#local-z', 'value'), '375');
  assert.equal(await read('#activity-label'), 'People');
  await until(async () => (await status())?.people, 'Classic people markers');
  assert.equal((await status()).bots, 0);
  await js(find(switchLink) + '.focus()');
  await tab.call('Input.dispatchKeyEvent', {type: 'keyDown', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13});
  await tab.call('Input.dispatchKeyEvent', {type: 'keyUp', key: 'Enter', code: 'Enter', windowsVirtualKeyCode: 13});
  await until(async () => await js("location.pathname === '/'") &&
    await read('#local-z', 'value') === '375', 'keyboard navigation back to Leaflet');
  assert.equal(saved, await camera(switchLink));
  assert.doesNotMatch(await read('.live-legend'), /emitters/i);
  const firstDot = await until(async () => { const sample = await status(); return sample?.people && sample.bots && sample; },
    'separate person and bot markers', 18000);
  await until(async () => { const sample = await status(); return sample.people && sample.hash !== firstDot.hash; }, 'avatar movement', 18000);
  await until(async () => { const sample = await status(); return sample.bots && !sample.people; }, 'person opt-out', 18000);

  await tab.call('Emulation.setDeviceMetricsOverride', {width: 390, height: 844, deviceScaleFactor: 2, mobile: true});
  assert.equal(await js('document.documentElement.scrollWidth <= innerWidth'), true);
  assert.equal(await js(`${find(switchLink)}.getBoundingClientRect().width > 0`), true);
  await click('#close-selection');
  await navigate(base);
  await navigate(base + '/classic#x=256384&y=256384&zoom=-4');
  await live();
  assert.equal((await status()).activity, 0);
  assert.equal(await read('#live-quality'), '');
  await navigate(base + '/#x=256384&y=256384&zoom=-4');
  await live();
  await until(async () => /density/.test(await read('#live-quality')), 'overview aggregation');
  assert.ok((await status()).activity);

  // A second launcher takes an explicit endpoint from a separately started relay.
  const plain = child('python3', ['eng/demo.py', '--sample', '--relay-url', source.url, '--port', '0']);
  const external = await ready(plain, 'Map demo: ');
  for (const pathname of ['/', '/classic']) {
    await navigate(external + pathname);
    await live();
    assert.equal(await read('#live-source'), 'Configured relay');
  }
  await stop(demo);
  await until(async () => ['Connecting', 'Disconnected'].includes(await read('#live-status')), 'relay outage');
  const relay = new URL(source.url);
  await assert.rejects(fetch('http://' + relay.host + '/health/live'));
  await click(switchLink);
  await until(() => js("location.pathname === '/'"), 'Leaflet navigation during outage');
  await until(async () => String(await read('#map-subtitle')).includes('regions'), 'raster after outage');

  const scaled = child('python3', ['eng/demo.py', '--sample-regions', '10000', '--port', '0']);
  const scaledUrl = await ready(scaled, 'Map demo: ');
  const mapResponse = await fetch(scaledUrl + '/api/map');
  const largeJson = await mapResponse.text();
  const largeCatalog = JSON.parse(largeJson);
  assert.equal(largeCatalog.regions.length, 10000);
  assert.equal(largeCatalog.regions.at(-1).name, 'Pelican 100-100');
  console.log(`10,000-region catalog is ${(Buffer.byteLength(largeJson) / 1e6).toFixed(2)} MB uncompressed.`);
  for (const pathname of ['/', '/classic']) {
    const mobile = pathname === '/classic';
    await tab.call('Emulation.setDeviceMetricsOverride',
      {width: mobile ? 390 : 1150, height: 844, deviceScaleFactor: 2, mobile});
    const scrollOffset = mobile ? 'scrollLeft' : 'scrollTop';
    const scrollExtent = mobile ? 'scrollWidth' : 'scrollHeight';
    await navigate(scaledUrl + pathname);
    assert.equal(await read('#region-count'), mobile ? '0' : '10,000');
    const searchMs = await js(`(() => {
      const start = performance.now();
      const input = document.querySelector('#search');
      input.value = 'Pelican 100-100';
      input.dispatchEvent(new Event('input'));
      document.querySelector('#search-form').requestSubmit();
      return performance.now() - start;
    })()`);
    assert.match(await read('#selection-title'), /Pelican 100-100/);
    await js(`(() => {
      const input = document.querySelector('#search');
      input.value = ${mobile ? "'Pelican'" : "''"};
      input.dispatchEvent(new Event('input'));
      if (${mobile}) document.querySelector('#search-form').requestSubmit();
      const list = document.querySelector('#regions');
      list.${scrollOffset} = list.${scrollExtent};
    })()`);
    const lastRow = '.region-list-row[aria-posinset="10000"]';
    await until(() => js(find(lastRow) + " !== null"),
      'scroll to region 10,000');
    const rowCount = await js("document.querySelectorAll('.region').length");
    assert.ok(rowCount < 32, rowCount);
    const offset = await read('#regions', scrollOffset);
    await delay(2500);
    assert.equal(await read('#regions', scrollOffset), offset);
    assert.ok(await js(find(lastRow) + " !== null"));
    console.log(`${pathname} search and selection took ${searchMs.toFixed(1)} ms with ${rowCount} mounted rows.`);
  }

  const named = child('python3', ['-c', `
import sys
from pathlib import Path
from types import SimpleNamespace
sys.path.insert(0, 'eng')
from demo import MapSource, listen, sample_tile
root = Path(sys.argv[1])
name = 'Map Lab Matériaux 🎨'
(root / 'map-1-0-0-objects.png').write_bytes(sample_tile(1, 1000, 1000))
metadata = SimpleNamespace(read=lambda: dict(regions=[
    dict(x=0, y=0, name=name, online=True, users=2, rating='Mature'),
    dict(x=1, y=0, name='Offline Region', online=False, users=0, rating='PG'),
    dict(x=2, y=0, name='Unknown Status Region', online=None, users=None, rating='PG'),
]))
with listen(MapSource(root, metadata=metadata), 0, {'gridAuthority': '127.0.0.1:8002', 'live': None}) as server:
    print(f'Map demo: http://127.0.0.1:{server.server_port}', flush=True)
    server.serve_forever()
`, workspace]);
  const grid = await ready(named, 'Map demo: ');
  const hop = 'hop://127.0.0.1:8002/Map%20Lab%20Mat%C3%A9riaux%20%F0%9F%8E%A8/3/254/450';
  await navigate(grid + '/');
  const staticZoomTiles = await checkRapidLeafletZoomOut();
  await click('#grid-toggle');
  await click('#labels-toggle');
  const hatch = '.offline-region-hatch';
  await until(async () => await read(hatch, 'naturalWidth') === 1, 'offline-region hatching');
  assert.equal(await js(`document.querySelectorAll('${hatch}').length`), 1);
  assert.match(await js(`getComputedStyle(${find(hatch)}).backgroundImage`), /repeating-linear-gradient/);
  assert.equal(await js(`getComputedStyle(${find(hatch)}).pointerEvents`), 'none');
  await click('.region[data-key="0,0"]');
  await js(`[3, 254, 450].forEach((value, i) => {
    const input = document.querySelector('#local-' + 'xyz'[i]);
    input.value = value;
    input.dispatchEvent(new Event('input'));
  });`);
  assert.equal(await read('#open-viewer', 'href'), hop);
  await click(switchLink);
  await until(async () => await read('#open-viewer', 'href') === hop, 'identical Firestorm location on Classic');
  // Capture the browser clipboard call without replacing the user's clipboard.
  await js(`Object.defineProperty(navigator, 'clipboard', {value: {
    async writeText(text) { window.copiedLocation = text; },
  }});`);
  await click('#copy-location');
  assert.equal(await js('window.copiedLocation'), hop);
  assert.equal(await read('#handoff-status'), 'Location link copied.');
  await js(`document.querySelector('#search').value = 'Offline Region';
    document.querySelector('#search-form').requestSubmit()`);
  assert.equal(await read('#open-viewer', 'href'), '');
  assert.match(await read('#handoff-status'), /offline/i);
  assert.equal(tab.events.filter(event => event.method === 'Runtime.exceptionThrown').length, 0);
  await check3d();
  console.log(`Rapid Leaflet zoom-out covered at most ${liveZoomTiles} tiles with live activity and ${staticZoomTiles} tiles on the static map.`);
  console.log(`Both 2D viewers passed navigation, shared layer settings, sprite heading, live motion, region updates, opt-out, density, tab resume, external-endpoint and teleport-link checks in ${version.Browser}.`);
} finally {
  tab?.close();
  if (browser) {
    try { await browser.call('Browser.close'); } catch { /* It may close the socket before replying. */ }
    browser.close();
  }
  if (retrySummary()) console.log(retrySummary());
  await stopAll();
  await guard.release();
}
