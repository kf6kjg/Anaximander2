import assert from 'node:assert/strict';
import test from 'node:test';
import {ATLAS_SIDE, MAX_COLUMNS, SKY_COLUMNS, SKY_ROWS, SPLIT_BUDGET, SPLIT_PIECES, WINDOW} from './view3d-aerial.js';
import {FRAGMENT_SHADER} from './view3d-aerial-glsl.js';
import {nearFar, viewDepth} from './view3d-logic.js';

// The GLSL is compared with the JS reference by eng/test-demo-browser.mjs --only-3d (drawn pixels against `apply` and `pathPieces`); Node cannot run it, so
// these tests pin what it can: the constants the walk shares with the reference, the uniforms the plumbing in view3d-haze.js sets, and the depth decoding.
test('the shader takes its walk limits and table sizes from the reference module', () => {
  assert.ok(!FRAGMENT_SHADER.includes('$' + '{'), 'every placeholder was filled');
  assert.match(FRAGMENT_SHADER, new RegExp(`const int MAX_COLUMNS = ${MAX_COLUMNS};`));
  assert.match(FRAGMENT_SHADER, new RegExp(`const int SPLIT_PIECES = ${SPLIT_PIECES};`));
  assert.match(FRAGMENT_SHADER, new RegExp(`const int SPLIT_BUDGET = ${SPLIT_BUDGET};`));
  assert.ok(FRAGMENT_SHADER.includes(`${WINDOW - 1}.0`) && FRAGMENT_SHADER.includes(`${ATLAS_SIDE}`) && FRAGMENT_SHADER.includes(`${SKY_COLUMNS}.0`) && FRAGMENT_SHADER.includes(`${SKY_ROWS}.0`));
});

test('the shader declares every uniform the pass sets and writes a fragment colour', () => {
  for (const name of ['colorTexture', 'depthTexture', 'u_lookTex', 'u_regionTex', 'u_cellTex', 'u_skyTex', 'u_nearFar', 'u_reversed', 'u_tan', 'u_eyeToGrid', 'u_camLocal',
    'u_camRegion', 'u_window', 'u_void', 'u_zRange', 'u_rect', 'u_voidCol', 'u_mode', 'u_background', 'u_waterTiles', 'waterDepthTexture', 'u_waterDepth']) {
    assert.match(FRAGMENT_SHADER, new RegExp(`uniform [A-Za-z0-9]+ ${name};`), name);
  }
  assert.ok(FRAGMENT_SHADER.includes('out vec4 fragColor;') && !FRAGMENT_SHADER.includes('out_FragColor') && !FRAGMENT_SHADER.includes('czm_'), 'no engine names left over');
  assert.ok(FRAGMENT_SHADER.includes('precision highp sampler2D;'), 'texelFetch on the look tables needs full precision samplers');
});

test('the depth decode is the arithmetic of viewDepth for both buffers', () => {
  assert.ok(FRAGMENT_SHADER.includes('n * f / (r * (f - n) + n)'), 'reversed');
  assert.ok(FRAGMENT_SHADER.includes('2.0 * n * f / ((f + n) - z * (f - n))') && FRAGMENT_SHADER.includes('float z = r * 2.0 - 1.0;'), 'standard');
  // The same two formulas, written out here, equal the page's helper (so the text above is the decode the page tests state).
  const [n, f] = nearFar(300);
  for (const distance of [n, 5, 100, 4000, 90000]) {
    const standard = ((2 * n * f / distance) - (f + n)) / (n - f) * 0.5 + 0.5;
    const reversed = (n * f / distance - n) / (f - n);
    assert.ok(Math.abs(viewDepth(standard, n, f) / distance - 1) < 1e-9);
    assert.ok(Math.abs(viewDepth(reversed, n, f, true) / distance - 1) < 1e-9);
    assert.ok(Math.abs(n * f / (reversed * (f - n) + n) / distance - 1) < 1e-9);
    const z = standard * 2 - 1;
    assert.ok(Math.abs(2 * n * f / ((f + n) - z * (f - n)) / distance - 1) < 1e-9);
  }
  assert.ok(FRAGMENT_SHADER.includes('r <= 0.0 ? NODEPTH') && FRAGMENT_SHADER.includes('r >= 0.9999999'), 'the clear value of each buffer is no depth');
});
