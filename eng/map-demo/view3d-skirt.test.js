import assert from 'node:assert/strict';
import test from 'node:test';
import {BAND_EDGE, DARKEN_DEPTH, DEEPEST_SHARE, GRAIN, LAYERS, MIP_BIAS, MIP_CAP, PERIOD, STRATA_AMPLITUDE, WARP_SHARE, WARP_SPAN, band, hash, mipLevel, noise, reduce,
  shade, skirtColour, strata, waves} from './view3d-skirt.js';
import {FRAGMENT_SHADER, VERTEX_SHADER} from './view3d-skirt-glsl.js';

const near = (actual, expected, tolerance = 1e-12, message) => assert.ok(Math.abs(actual - expected) <= tolerance, message ?? `${actual} is not ${expected}`);

test('the gradient is the owner\'s rule of ADR 0074: 100% at the top, 35% from 20 m down, linear between, in absolute metres', () => {
  assert.equal(shade(0), 1);
  assert.equal(shade(-3), 1);
  near(shade(1), 1 - 0.65 / 20);
  near(shade(5), 1 - 0.65 * 5 / 20);
  near(shade(10), (1 + 0.35) / 2);
  near(shade(20), 0.35);
  assert.equal(shade(500), shade(20));
  assert.equal(DARKEN_DEPTH, 20);
  assert.equal(DEEPEST_SHARE, 0.35);
});

test('the edge colour is read from the coarse mip: the screen\'s level (never below 0) plus the bias, capped', () => {
  assert.equal(mipLevel(-2), MIP_BIAS);
  assert.equal(mipLevel(0), MIP_BIAS);
  assert.equal(mipLevel(1), MIP_BIAS + 1);
  assert.equal(mipLevel(MIP_CAP), MIP_CAP);
  assert.equal(mipLevel(40), MIP_CAP);
  assert.ok(MIP_BIAS >= 4 && MIP_BIAS <= 5, 'roughly 4 to 5 levels');
});

// Golden vectors of the integer hash and the noise: the GLSL runs the same arithmetic on uints, so these values are what a GPU must reproduce.
test('the hash and the noises have fixed values (the GLSL does the same integer arithmetic)', () => {
  const hashes = [[0, 1, 0.04828828573226929], [-3, 5, 0.42802512645721436], [12345, 16, 0.39960920810699463]];
  for (const [i, salt, expected] of hashes) near(hash(i, salt), expected, 0, `hash(${i}, ${salt})`);
  near(noise(0.5, 3), -0.21993517875671387);
  near(noise(-2.3, 9), -0.8126524381637574);
  near(band(0.9, 1), -0.3827730817794799);
  near(band(5.1, 2), -0.8177477121353149);
  const [w1, w2] = waves(100.5, 200.25);
  near(w1, -1.0317781562191668);
  near(w2, 0.34272147608591397);
  for (let i = -50; i < 50; i++) for (const salt of [1, 2, 3, 4, 5, 17, 18, 19]) {
    const h = hash(i, salt);
    assert.ok(h >= 0 && h < 1);
    assert.equal(h * 16777216, Math.floor(h * 16777216), 'a multiple of 2^-24, so a 32-bit float holds it exactly');
  }
});

test('the strata have fixed values at grid positions (golden vectors)', () => {
  const golden = [
    [[256000, 256000, 0], 0.9668817811369641],
    [[256000, 256000, 10], 1.0202556925628206],
    [[256300.5, 256123.25, 23.7], 1.006782770105676],
    [[0, 0, 0], 0.9668817811369641],
    [[1023.9, 5, -4], 0.9820669591032574],
    [[260000.1, 256255.9, 142], 0.971575119522961],
    [[256256, 256000, 3.3], 0.9907462848348273],
  ];
  for (const [[x, y, z], expected] of golden) near(strata(x, y, z), expected, 1e-12, `strata(${x}, ${y}, ${z})`);
});

test('the strata are faint, deterministic, periodic, and continuous across tile and region seams', () => {
  assert.equal(STRATA_AMPLITUDE, 0.119, 'about 8 to 12 percent');
  let low = 9, high = -9;
  for (let i = 0; i < 4000; i++) {
    const x = 256000 + (i * 7.31) % 1500, y = 256000 + (i * 3.77) % 1500, z = ((i * 1.913) % 90) - 5;
    const v = strata(x, y, z);
    low = Math.min(low, v); high = Math.max(high, v);
    assert.equal(v, strata(x, y, z), 'deterministic');
    near(v, strata(x + PERIOD, y - 2 * PERIOD, z), 1e-9, 'periodic, so a coordinate may be reduced');
  }
  assert.ok(low >= 1 - STRATA_AMPLITUDE - 1e-12 && high <= 1 + STRATA_AMPLITUDE + 1e-12, `range ${low} to ${high}`);
  assert.ok(high - low > 0.1, 'and not flat');
  // A skirt wall along a region edge crosses tile seams (256 m) and region seams at 256 m multiples; there must be no step in x, y or z.
  const step = 1e-4;
  for (const seam of [256, 512, 1024, 256000, 256256]) {
    for (const z of [0, 7.7, 41.2]) {
      near(strata(seam - step, 1000, z), strata(seam + step, 1000, z), 2e-3, `x seam ${seam}`);
      near(strata(500, seam - step, z), strata(500, seam + step, z), 2e-3, `y seam ${seam}`);
    }
  }
  for (let z = -3; z < 60; z += 0.37) near(strata(256300, 256100, z), strata(256300, 256100, z + 1e-4), 2e-3, `z ${z}`);
  assert.equal(reduce(PERIOD), 0);
  near(reduce(-1), PERIOD - 1);
});

test('the strata are layers: their scale runs from a few tenths of a metre to a few metres', () => {
  assert.ok(LAYERS.some(l => l.thickness >= 2 && l.thickness <= 5) && LAYERS.some(l => l.thickness <= 0.4 && l.thickness >= 0.2));
  const column = [];
  for (let z = 0; z < 24; z += 0.05) column.push(strata(256100, 256000, z));
  const sorted = [...column].sort((a, b) => a - b);
  assert.ok(sorted[sorted.length - 1] - sorted[0] > 0.1, 'visible layering in a wall');
  // The layers wave: the same height at another place along the wall is a different layer.
  const along = [];
  for (let x = 0; x < 128; x += 8) along.push(strata(256000 + x, 256000, 12));
  assert.ok(Math.max(...along) - Math.min(...along) > 0.02, 'the layers undulate along the wall');
});

test('a skirt pixel is the edge colour darkened by the depth and, with strata, by the strata; plain leaves out only the strata', () => {
  const edge = [0.8, 0.5, 0.2];
  const plain = skirtColour(edge, 10, 256100, 256000, 30, false);
  plain.forEach((c, i) => near(c, edge[i] * shade(10)));
  const full = skirtColour(edge, 10, 256100, 256000, 30, true);
  full.forEach((c, i) => near(c, Math.min(1, edge[i] * shade(10) * strata(256100, 256000, 30))));
  const ratios = full.map((c, i) => c / plain[i]);
  near(ratios[0], ratios[1], 1e-9, 'tinted from the edge colour: the same lightness change on every channel');
  near(ratios[1], ratios[2], 1e-9);
  assert.deepEqual(skirtColour([1, 1, 1], 0, 0, 0, 0, false), [1, 1, 1]);
  assert.deepEqual(skirtColour([1, 1, 1], 0, 256000, 256000, 10, true).map(c => c <= 1), [true, true, true], 'clamped');
});

test('the shader text carries the module\'s constants and reads the primitive\'s attributes and the drape as the page sets them', () => {
  assert.ok(!FRAGMENT_SHADER.includes('$' + '{'), 'every placeholder was filled');
  for (const [name, value] of [['PERIOD', PERIOD], ['DARKEN_DEPTH', DARKEN_DEPTH], ['DEEPEST_SHARE', DEEPEST_SHARE], ['MIP_BIAS', MIP_BIAS], ['MIP_CAP', MIP_CAP],
    ['BAND_EDGE', BAND_EDGE], ['WARP_SHARE', WARP_SHARE], ['WARP_SPAN', WARP_SPAN]]) {
    assert.match(FRAGMENT_SHADER, new RegExp(`const float ${name} = ${String(value).includes('.') ? String(value).replace('.', '\\.') : value + '\\.0'};`), name);
  }
  for (const layer of LAYERS) assert.ok(FRAGMENT_SHADER.includes(`light += ${Number.isInteger(layer.amplitude) ? layer.amplitude + '.0' : layer.amplitude} * band1(`), `layer ${layer.salt}`);
  for (const grain of GRAIN) assert.ok(FRAGMENT_SHADER.includes(`noise1((z + fields[${grain.field}]) * ${grain.scale}.0 + `), `grain ${grain.salt}`);
  for (const [sentence, text] of [['the hash multipliers', '0x27d4eb2du'], ['', '0x165667b1u'], ['', '0x85ebca6bu'], ['', '0xc2b2ae35u'], ['the integer shifts', 'h ^= h >> 15u;']]) {
    assert.ok(FRAGMENT_SHADER.includes(text), sentence || text);
  }
  for (const name of ['map', 'u_gridOffset', 'u_strata']) assert.match(FRAGMENT_SHADER, new RegExp(`uniform [A-Za-z0-9]+ ${name};`), name);
  assert.ok(FRAGMENT_SHADER.includes('out vec4 fragColor;') && FRAGMENT_SHADER.includes('textureLod(map, vUv, min(natural + MIP_BIAS, MIP_CAP))'));
  assert.ok(VERTEX_SHADER.includes('in float _anaxskirt;') && VERTEX_SHADER.includes('in vec2 uv;') && VERTEX_SHADER.includes('uniform mat4 modelMatrix;'));
});

test('the hash\'s multipliers and shifts in the shader are the module\'s', async () => {
  const source = await import('node:fs').then(fs => fs.readFileSync(new URL('./view3d-skirt.js', import.meta.url), 'utf8'));
  for (const constant of ['0x27d4eb2d', '0x165667b1', '0x85ebca6b', '0xc2b2ae35']) assert.ok(source.includes(constant) && FRAGMENT_SHADER.includes(constant + 'u'), constant);
  assert.ok(source.includes('h ^= h >>> 15;') && source.includes('h ^= h >>> 13;') && source.includes('h ^= h >>> 16;') && source.includes('(h >>> 8) / 16777216'));
  assert.ok(FRAGMENT_SHADER.includes('h ^= h >> 15u;') && FRAGMENT_SHADER.includes('h ^= h >> 13u;') && FRAGMENT_SHADER.includes('h ^= h >> 16u;') && FRAGMENT_SHADER.includes('float(h >> 8u) / 16777216.0'));
});
