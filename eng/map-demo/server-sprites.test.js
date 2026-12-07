import test from 'node:test';
import assert from 'node:assert/strict';
import {groundShadow, readSpriteLight} from './server-sprites.js';

// A PNG-shaped byte sequence: the signature, then chunks (length, type, data, CRC); the CRC is not checked by the reader.
function png(...chunks) {
  const parts = [Uint8Array.from([137, 80, 78, 71, 13, 10, 26, 10])];
  for (const [type, data] of chunks) {
    const chunk = new Uint8Array(12 + data.length);
    const view = new DataView(chunk.buffer);
    view.setUint32(0, data.length);
    chunk.set([...type].map(c => c.charCodeAt(0)), 4);
    chunk.set(data, 8);
    parts.push(chunk);
  }
  return Uint8Array.from(parts.flatMap(part => [...part]));
}

function lightChunk(sun, alpha, heightCm, heights) {
  const data = new Uint8Array(10 + heights.length);
  const view = new DataView(data.buffer);
  data[0] = 1;
  sun.forEach((value, index) => view.setInt16(1 + index * 2, Math.round(value * 32767)));
  data[7] = alpha;
  view.setUint16(8, heightCm);
  data.set(heights, 10);
  return ['anXs', data];
}

const south45 = [0, -Math.SQRT1_2, Math.SQRT1_2];

test('the light chunk is read after other chunks and checked against the image size', () => {
  const bytes = png(['IHDR', new Uint8Array(13)], lightChunk(south45, 128, 250, [255, 0]), ['IEND', new Uint8Array()]);
  const light = readSpriteLight(bytes, 2, 1);
  assert.ok(Math.abs(light.sun[1] + Math.SQRT1_2) < 1e-4);
  assert.equal(light.shadowAlpha, 128 / 255);
  assert.equal(light.heightM, 2.5);
  assert.deepEqual([...light.heights], [255, 0]);
  assert.equal(readSpriteLight(bytes, 3, 1), undefined, 'a height per pixel or nothing');
  assert.equal(readSpriteLight(png(['IEND', new Uint8Array()]), 2, 1), undefined, 'an unlit sprite');
});

test('the ground shadow falls away from the light and turns with the sprite', () => {
  const light = {sun: south45, shadowAlpha: .5, heightM: 1, heights: Uint8Array.from([255])};
  const covered = shadow => [...shadow.mask.keys()].filter(i => shadow.mask[i]).map(i => [i % shadow.columns, Math.floor(i / shadow.columns)]);
  // Light from the south at 45 degrees: a 1 m top throws its shadow 1 m north, which is up in a sprite facing north.
  const facingNorth = groundShadow(light, 1, 1, 1, 0);
  assert.equal(facingNorth.margin, 2);
  assert.deepEqual(covered(facingNorth), [[2, 1], [2, 2]]);
  // Turned a quarter turn clockwise to face east, north is the sprite's left.
  assert.deepEqual(covered(groundShadow(light, 1, 1, 1, Math.PI / 2)), [[1, 2], [2, 2]]);
});

test('no ground shadow under a low light or from a flat object', () => {
  const flat = {sun: south45, shadowAlpha: .5, heightM: 0, heights: Uint8Array.from([0])};
  assert.equal(groundShadow(flat, 1, 1, 1, 0), undefined);
  const dusk = {sun: [0, -.999, .04], shadowAlpha: .5, heightM: 1, heights: Uint8Array.from([255])};
  assert.equal(groundShadow(dusk, 1, 1, 1, 0), undefined);
});

test('a long shadow is cut at 64 source pixels', () => {
  const low = {sun: [0, -.995, .1], shadowAlpha: .5, heightM: 20, heights: Uint8Array.from([255])};
  const shadow = groundShadow(low, 1, 1, 1, 0);
  assert.equal(shadow.margin, 65);
  assert.equal(shadow.mask.reduce((sum, value) => sum + value, 0), 65);
});
