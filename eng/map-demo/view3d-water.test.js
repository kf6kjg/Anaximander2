import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {decodeLook, decodeWater, parseLookFile} from './view3d-aerial.js';
import * as water from './view3d-water.js';
import {BED_MAX_PATH, BED_REFINE, BED_STEPS, EDGE_FADE, EXIT_FADE, FAR_RIPPLE, IOR, LAYERS, MARCH_REACH, MARCH_STEPS, MARCH_THICKNESS, MARCH_THICKNESS_SHARE, MAX_PATH, MENISCUS, MENISCUS_WIDTH, MIN_FORWARD,
  OCEAN_DEPTH, PANE_GLINT, PANE_REFLECT_CAP, PANE_STEP, PLANE_TOLERANCE, PLANE_TOLERANCE_SHARE, REFINE_STEPS, REFRACT_SLOPE, REFRACTION_ON, STRUCTURE_LIFT, STRUCTURE_REFINE, STRUCTURE_STEPS, WALK_COLUMNS, bedLimit, bedRay,
  GLINT_LEVELS, GLINT_SLOPE, depthOf, edgeFade, exitShare, flatten, followWater, fresnel, glintAlpha, glintGain, glintVariance, glitter, keptWavef, punctual, layerLod, leaveWater, lostAt, lostVariance, meniscusWeight, oceanSeen, refract, refractedRay, refractionNormal, shade, shadeOcean, shadeOverScene,
  FIELD_CELLS, FIELD_COARSE, FIELD_NORMAL_REACH, SIDE_AMBIENT, structureFirst, surfaceNormal, traceBed, waterPath, waterTable, wavePhases,
  causticFactor, causticFade} from './view3d-water.js';
import {VERTEX_SHADER, fragmentShader} from './view3d-water-glsl.js';
import {CAUSTIC_BRACKETS, CAUSTIC_CODES, CAUSTIC_SLICES, FINEST, causticArrayLayer, causticBias, causticGain, causticPatterns, causticRead} from './view3d-caustics.js';

// Made by the C# reference (UnitTests.Eep.WaterViewTests); the mirror must reproduce it.
const golden = JSON.parse(readFileSync(new URL('./testdata/water-golden.json', import.meta.url), 'utf8'));
const looks = golden.looks.map(l => ({...decodeLook(l), water: decodeWater(l.water)}));

test('the page mirror reproduces the C# reference water for every golden case', () => {
  assert.ok(golden.cases.length >= 64);
  let worst = 0;
  for (const c of golden.cases) {
    const look = looks[c.look];
    const result = shade({view: c.view, distance: c.distance, depth: c.depth, lit: c.lit, bed: c.bed, w1: c.w1, w2: c.w2, w3: c.w3},
      look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(result.target[i] - c.target[i]), Math.abs(result.color[i] - c.color[i]));
    worst = Math.max(worst, Math.abs(result.alpha - c.alpha));
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
});

test('the page mirror reproduces the C# reference ocean for every golden case', () => {
  assert.equal(golden.oceanDepth, OCEAN_DEPTH);
  assert.equal(golden.farRipple, FAR_RIPPLE);
  assert.ok(golden.ocean.length >= 24);
  let worst = 0;
  for (const c of golden.ocean) {
    const target = shadeOcean({view: c.view, distance: c.distance, lit: c.lit, ripple: c.ripple, w1: c.w1, w2: c.w2, w3: c.w3},
      looks[golden.void], looks[golden.void].water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(target[i] - c.target[i]));
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
});

test('the ocean flattens its waves by the ripple strength and keeps a floor of them', () => {
  const w = [0.3, -0.2, Math.sqrt(1 - 0.13)];
  const slope = n => Math.hypot(n[0], n[1]) / n[2];
  const base = slope(w);
  assert.ok(Math.abs(slope(flatten(w, 1)) - base) < 1e-12);
  assert.ok(Math.abs(slope(flatten(w, 0)) - base * FAR_RIPPLE) < 1e-12);
  assert.ok(slope(flatten(w, 0.5)) > slope(flatten(w, 0)) && slope(flatten(w, 0.5)) < slope(flatten(w, 1)));
  assert.deepEqual(flatten(w, NaN), flatten(w, 0));
  assert.deepEqual(flatten(w, 7), flatten(w, 1));
});

test('a schema 3 look file carries water values and a schema 2 file none', () => {
  const look = golden.looks[0];
  const {name, water, ...aerial} = look;
  const base = {format: 'anaximander-aerial', void: 0, sky: golden.sky, regions: [{x: 1, y: 2, floor: 0, water: 5120, cells: [0, 4096]}]};
  const v3 = parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky, looks: [{...aerial, water}], regions: base.regions});
  // The current schema (4, ADR 0069) has the shape of schema 3.
  assert.equal(parseLookFile({format: base.format, version: 4, void: 0, sky: base.sky, looks: [{...aerial, water}], regions: base.regions}).water, true);
  assert.throws(() => parseLookFile({format: base.format, version: 5, void: 0, sky: base.sky, looks: [{...aerial, water}], regions: base.regions}), /unsupported/);
  assert.equal(v3.water, true);
  assert.ok(v3.looks[0].water.thick > 0);
  const v2 = parseLookFile({format: base.format, version: 2, void: 0, sky: base.sky, looks: [aerial], regions: base.regions});
  assert.equal(v2.water, false);
  assert.equal(v2.looks[0].water, null);
  // A schema 3 look without water, or with a code out of range, is refused.
  assert.throws(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky, looks: [aerial], regions: base.regions}));
  assert.throws(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky,
    looks: [{...aerial, water: {...water, fog: [0, 0, 2000]}}], regions: base.regions}));
  // The sun's elevation is capped at +-90 degrees and its azimuth at 359 3/4 (quarter degrees).
  for (const sun of [[0, 361], [0, -361], [1440, 0], [-1, 0]]) {
    assert.throws(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky,
      looks: [{...aerial, water: {...water, sun}}], regions: base.regions}), /bad water look/, String(sun));
  }
  assert.doesNotThrow(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky,
    looks: [{...aerial, water: {...water, sun: [1439, 360]}}], regions: base.regions}));
  const table = waterTable(v3);
  assert.equal(table.width, 7);
  assert.equal(table.data.length, 7 * 4);
});

test('the depth code is finer near the surface', () => {
  assert.equal(depthOf(0), 0);
  assert.equal(depthOf(1), 64);
  assert.ok(depthOf(1 / 255) < 0.001);
});

test('the wave phases keep single-precision arithmetic small and match the absolute positions', () => {
  const rx = 1000, ry = 1003, p = wavePhases(rx, ry);
  for (const [i, [sx, sy]] of LAYERS.entries()) {
    const local = [37.5, 101.25];
    const absolute = [(rx * 256 + local[0]) * sx, (ry * 256 + local[1]) * sy];
    const relative = [p.layers[i][0] + local[0] * sx, p.layers[i][1] + local[1] * sy];
    for (let k = 0; k < 2; k++) assert.ok(Math.abs((absolute[k] - relative[k]) - Math.round(absolute[k] - relative[k])) < 1e-6);
  }
  assert.ok(p.warp.every(a => a >= 0 && a < 2 * Math.PI));
});

// ADR 0076: the three.js page's water over the scene it reads.
test('the page mirror reproduces the C# reference water over the scene for every golden case', () => {
  assert.ok(golden.scene.length >= 64);
  let worst = 0, panes = 0, deep = 0;
  for (const c of golden.scene) {
    const look = looks[c.look];
    const target = shadeOverScene({view: c.view, distance: c.distance, path: c.path, lit: c.lit, behind: c.behind, w1: c.w1, w2: c.w2, w3: c.w3, pane: c.pane},
      look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(target[i] - c.target[i]));
    if (c.pane) panes++;
    if (c.path === null) deep++;
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(panes >= 12 && deep >= 8, `the cases cover panes (${panes}) and nothing behind (${deep})`);
});

test('the glitter\'s lost slope variance matches the C# reference: the tables, the mip levels and the widened lobe', () => {
  const g = golden.glint;
  const close = (a, b, what) => { assert.equal(a.length, b.length, what); a.forEach((x, i) => assert.ok(Math.abs(x - b[i]) <= 1e-12, `${what} ${i}: ${x} vs ${b[i]}`)); };
  close(lostVariance(Uint8Array.from(g.small.rgb), g.small.size), g.small.table, 'seeded map');
  assert.equal(g.map.table.length, Math.log2(g.map.size) + 1);
  assert.ok(g.map.table.length <= GLINT_LEVELS);
  assert.equal(g.map.table[0], 0);
  assert.deepEqual(lostVariance(new Uint8Array(27), 3), [], 'not a power of two: no widening');
  assert.ok(g.lods.length >= 24);
  for (const c of g.lods) {
    const lod = layerLod(c.local, c.phase, LAYERS[c.layer], c.gx, c.gy, g.map.size);
    assert.ok(Math.abs(lod - c.lod) <= 1e-9, `lod ${lod} vs ${c.lod}`);
    assert.ok(Math.abs(lostAt(g.map.table, lod) - c.lost) <= 1e-12);
  }
  assert.equal(lostAt([], 3), 0);
  assert.ok(Math.abs(glintVariance([0.01, 0.01, 0.01], 0.5) - 0.25 * 0.25 * 0.01 * (1 + 0.16 + 0.36)) < 1e-15);
  let worst = 0, unlit = 0, widened = 0;
  for (const c of g.shading) {
    const look = looks[c.look];
    assert.ok(Math.abs(glintAlpha(look.water.alpha, c.variance) - c.alpha) <= 1e-12);
    const target = shadeOverScene({view: c.view, distance: c.distance, path: null, lit: c.lit, behind: c.behind, w1: c.w1, w2: c.w2, w3: c.w3,
      glintVariance: c.variance}, look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(target[i] - c.target[i]));
    if (c.lit === 0) unlit++;
    if (c.variance > 0) widened++;
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(unlit >= 8 && widened >= 24, `the cases cover shadow (${unlit}) and widening (${widened})`);
});

// The widened glitter conserves the light of a supersample of the unwidened, clamped glitter. A seeded, smooth normal map (64 x 64
// texels, slopes of 0.15 rms, as the shipped map's) is read as the GPU's box mipmaps read it at levels 1 to 3 (a pixel spans 2 to 8 texels a side), with
// the open sea's slope (GLINT_SLOPE, what the page draws) and the full slope, at a high, a middle and a low sun. Over a fan of views covering the bloom (the half vector on a jittered grid of slopes), the sum of the widened lobe on each block's mean normal is compared with
// the sum over the block's texels of the sharp lobe (`punctual`, the viewer's clamp of 10 included) divided by the texels a block holds.
function seededNormalMap(size, seed) {
  let state = seed;
  const random = () => { state = (state * 1103515245 + 12345) % 2147483648; return state / 2147483648; };
  const waves = Array.from({length: 16}, () => {
    const kx = Math.round((random() - 0.5) * 12), ky = Math.round((random() - 0.5) * 12);
    return {kx, ky, phase: random() * 2 * Math.PI, amplitude: 1 / Math.max(1, Math.hypot(kx, ky))};
  });
  const slopes = [];
  for (let y = 0; y < size; y++) for (let x = 0; x < size; x++) {
    let sx = 0, sy = 0;
    for (const w of waves) { const s = Math.cos(2 * Math.PI * (w.kx * x + w.ky * y) / size + w.phase) * w.amplitude; sx += s * w.kx; sy += s * w.ky; }
    slopes.push([sx, sy]);
  }
  const rms = Math.sqrt(slopes.reduce((s, [a, b]) => s + a * a + b * b, 0) / slopes.length);
  const rgb = new Uint8Array(size * size * 3);
  slopes.forEach(([a, b], i) => {
    const x = a / rms * 0.15, y = b / rms * 0.15;
    [x, y, Math.sqrt(1 - x * x - y * y)].forEach((c, k) => { rgb[3 * i + k] = Math.round((c + 1) / 2 * 255); });
  });
  return {rgb, random};
}

test('the widened glitter carries the light of a supersample of the clamped sharp glitter, within 10 %', () => {
  const water = looks[golden.void].water, size = 64;
  const {rgb, random} = seededNormalMap(size, 11);
  const table = lostVariance(rgb, size);
  const texel = i => [rgb[3 * i] / 255 * 2 - 1, rgb[3 * i + 1] / 255 * 2 - 1, rgb[3 * i + 2] / 255 * 2 - 1];
  const unitOf = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
  const kept = (w, k) => unitOf([w[0] * k, w[1] * k, w[2]]);
  const brightest = c => Math.max(...c);
  const rows = [];
  for (const keep of [GLINT_SLOPE, 1]) for (const elevation of [73, 30, 12]) {
    const e = elevation * Math.PI / 180, light = [0, Math.cos(e), Math.sin(e)];
    const half = 3 * Math.sqrt(table.at(-1)) * keep + 0.3, steps = 40, views = [];
    for (let a = 0; a < steps; a++) for (let b = 0; b < steps; b++) {
      const h = unitOf([((a + random()) / steps * 2 - 1) * half, ((b + random()) / steps * 2 - 1) * half, 1]);
      const along = h[0] * light[0] + h[1] * light[1] + h[2] * light[2];
      const toEye = h.map((c, i) => 2 * along * c - light[i]);
      if (toEye[2] > 0.05) views.push(toEye);
    }
    const normals = Array.from({length: size * size}, (_, i) => kept(texel(i), keep));
    let sharp = 0;
    for (const toEye of views) for (const n of normals) sharp += brightest(punctual(n, toEye, light, water));
    sharp /= size * size;
    for (const level of [1, 2, 3]) {
      const b = 2 ** level, wide = glintAlpha(water.alpha, table[level] * keep * keep);
      let conserved = 0, before = 0;
      for (let by = 0; by < size; by += b) for (let bx = 0; bx < size; bx += b) {
        const mean = [0, 0, 0];
        for (let j = by; j < by + b; j++) for (let i = bx; i < bx + b; i++) texel(j * size + i).forEach((c, k) => { mean[k] += c / (b * b); });
        const n = kept(mean, keep);
        for (const toEye of views) {
          conserved += brightest(glitter(n, toEye, light, water, wide));
          before += brightest(punctual(n, toEye, light, {...water, alpha: wide}));
        }
      }
      const blocks = (size / b) ** 2;
      rows.push({keep, elevation, level, ratio: conserved / blocks / sharp, before: before / blocks / sharp});
    }
  }
  const off = rows.filter(r => !(Math.abs(r.ratio - 1) <= 0.1));
  assert.deepEqual(off, [], 'every case within 10 %: ' + JSON.stringify(rows.map(r => [r.keep, r.elevation, r.level, r.ratio.toFixed(3)])));
  // T7's finding, reproduced: the T5 lobe (no gain) was 2 to 13 times as bright as the supersample here.
  assert.ok(rows.every(r => r.before > 1.8) && Math.max(...rows.map(r => r.before)) > 8, 'the T5 lobe was brighter: ' + JSON.stringify(rows.map(r => r.before.toFixed(1))));
  // No widening, no gain; a lobe whose peak stays under the clamp keeps its light; a wider lobe never gains light.
  assert.ok(Math.abs(glintGain(0.4, water.alpha, water.alpha) - 1) < 1e-12);
  assert.ok(Math.abs(glintGain(1e-6, 0.01, 0.1) - 1) < 1e-12);
  assert.ok(glintGain(0.4, 0.0063, 0.02) < 1 && glintGain(0.4, 0.0063, 0.2) < glintGain(0.4, 0.0063, 0.02));
  assert.equal(glintGain(0, 0.01, 0.1), 1);
  assert.equal(GLINT_SLOPE, FAR_RIPPLE);
});

test('the glitter reads the waves with the open sea\'s slope and the sun\'s specular can be switched off', () => {
  const look = looks[golden.void], up = [0, 0, 1], tilt = [0.12, -0.05, 0.99];
  const base = {view: [0.1, 0.3, -0.95], distance: 600, path: null, lit: 1, behind: [0, 0, 0], w1: tilt, w2: up, w3: [-0.04, 0.08, 0.996], glintVariance: 0.002};
  // Without glintSlope the rule the C# golden vectors hold; with it, the kept slope and the conserved lobe.
  const old = shadeOverScene(base, look, look.water, look, golden.sky);
  const page = shadeOverScene({...base, glintSlope: GLINT_SLOPE}, look, look.water, look, golden.sky);
  const unlit = shadeOverScene({...base, lit: 0}, look, look.water, look, golden.sky);
  assert.notDeepEqual(page, old);
  // sun 0: the colour without the glitter, as in shadow; the rest of the surface (sky, fog) unchanged.
  assert.deepEqual(shadeOverScene({...base, glintSlope: GLINT_SLOPE, sun: 0}, look, look.water, look, golden.sky), unlit);
  const pane = {view: [0.98, 0.2, -0.05], distance: 80, path: 3, lit: 1, behind: [0.5, 0.4, 0.3], w1: up, w2: up, w3: up, pane: true, normal: [-1, 0, 0]};
  assert.deepEqual(shadeOverScene({...pane, sun: 0}, look, look.water, look, golden.sky), shadeOverScene({...pane, lit: 0}, look, look.water, look, golden.sky));
  // The kept layers: with keep 1 each layer is only normalised.
  const k = keptWavef(tilt, up, up, 0.5);
  assert.ok(Math.abs(k[0] - 0.5 * 0.06 / Math.hypot(0.06, -0.025, 0.99)) < 1e-12);
});

test('a pane seen from below the surface: the walk ends at the top plane (WaterView.PathToTop) and the colour matches the reference', () => {
  assert.ok(golden.climbing.length >= 16);
  let worst = 0, worstPath = 0, walks = 0;
  for (const c of golden.climbing) {
    // From the middle of a region of water at `top` with nothing drawn behind: where the top plane is reached inside the region, the walk ends there,
    // seen, with the sky showing.
    const water = (cx, cy) => cx === 1000 && cy === 1000 ? c.top : null;
    if (c.path * Math.hypot(c.view[0], c.view[1]) < 127) {
      const walked = waterPath([1000 * 256 + 128, 1000 * 256 + 128, c.height], c.view, c.top, Infinity, water);
      worstPath = Math.max(worstPath, walked.seen && walked.sky ? Math.abs(walked.path - c.path) : Infinity);
      walks++;
    }
    const look = looks[c.look];
    const target = shadeOverScene({view: c.view, distance: c.distance, path: c.path, lit: 0, behind: c.behind, w1: [0, 0, 1], w2: [0, 0, 1], w3: [0, 0, 1], pane: true},
      look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(target[i] - c.target[i]));
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(walks >= 4 && worstPath <= 1e-9, `the walk's path to the top plane over ${walks} cases: worst ${worstPath}`);
});

test('over the scene with the flat-bed path and the bed behind, the water is the blend\'s target (straight down: the 2D water)', () => {
  // The Cesium-era blend flattened the glint's normal toward up for views less than 30 degrees below the horizon; the page no longer does, so
  // there the two agree without the glitter (lit 0), and steeper they agree as they are.
  let steep = 0, shallow = 0;
  for (const c of golden.cases) {
    const look = looks[c.look], lit = -c.view[2] >= 0.5 ? c.lit : 0;
    if (-c.view[2] >= 0.5) steep++; else shallow++;
    const flat = Math.min(Math.max(Math.max(c.depth, 0.1) / Math.max(-c.view[2], 0.02), 0.1), MAX_PATH);
    const blend = shade({view: c.view, distance: c.distance, depth: c.depth, lit, bed: c.bed, w1: c.w1, w2: c.w2, w3: c.w3}, look, look.water, looks[golden.void], golden.sky);
    const over = shadeOverScene({view: c.view, distance: c.distance, path: flat, lit, behind: c.bed, w1: c.w1, w2: c.w2, w3: c.w3}, look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) assert.ok(Math.abs(over[i] - blend.target[i]) < 1e-12);
  }
  assert.ok(steep >= 16 && shallow >= 8, `${steep} steep and ${shallow} shallow cases`);
});

test('a pane is clear at a sliver, the deep water colour over a long path or with nothing behind, and never black', () => {
  const look = looks[golden.void], up = [0, 0, 1], behind = [0.55, 0.45, 0.3], side = [0.98, 0.2, -0.05];
  const pane = (path, seen = behind, lit = 0) => shadeOverScene({view: side, distance: 80, path, lit, behind: seen, w1: up, w2: up, w3: up, pane: true}, look, look.water, look, golden.sky);
  const deep = pane(null);
  assert.deepEqual(pane(Infinity, [0, 0, 0]), deep);
  assert.deepEqual(pane(NaN, [1, 1, 1]), deep);
  assert.ok(deep.reduce((a, b) => a + b) > 0.05, 'the deep colour is the water\'s own: ' + deep);
  const sliver = pane(0.1);
  assert.ok(Math.hypot(...sliver.map((c, i) => c - behind[i])) < 0.05, 'a sliver is nearly clear (the face reflects 2 % of the sky): ' + sliver);
  const far = pane(150 / look.water.thick);
  assert.ok(Math.hypot(...far.map((c, i) => c - deep[i])) < 0.2 * Math.hypot(...behind.map((c, i) => c - deep[i])), 'a long path is the deep colour: ' + far);
  // No waves: the wave normals change nothing on a pane.
  const tilted = shadeOverScene({view: side, distance: 80, path: 3, lit: 0, behind, w1: [0.3, 0, 0.95], w2: up, w3: [0, -0.2, 0.98], pane: true}, look, look.water, look, golden.sky);
  assert.deepEqual(tilted, pane(3));
});

test('the walk finds the path in the water: to what is drawn, through open faces, and nothing behind is deep', () => {
  // Region (1000, 1000) holds water at 30 m beside a lower neighbour to the east (water 20 m) and the void (none) to the north.
  const water = (cx, cy) => cx === 1000 && cy === 1000 ? 30 : cx === 1001 && cy === 1000 ? 20 : null;
  const x0 = 1000 * 256, y0 = 1000 * 256;
  // Straight down from the surface onto a bed 6 m below.
  assert.deepEqual(waterPath([x0 + 100, y0 + 100, 30], [0, 0, -1], 30, 6, water), {path: 6, seen: true, sky: false, exit: 'scene'});
  // Straight down onto nothing drawn: infinitely deep.
  assert.equal(waterPath([x0 + 100, y0 + 100, 30], [0, 0, -1], 30, Infinity, water).seen, false);
  // Through the west pane (from outside, below the water) toward the east, level: across the region, out through the east face above the neighbour's
  // water at 25 m, onto something drawn 400 m away: the path is the region's width.
  const east = waterPath([x0, y0 + 128, 25], [1, 0, 0], 30, 400, water);
  assert.ok(Math.abs(east.path - 256) < 1e-9 && east.seen && east.exit === 'face', JSON.stringify(east));
  // The same at 15 m: under the neighbour's water too, so the water goes on to its far side.
  const deeper = waterPath([x0, y0 + 128, 15], [1, 0, 0], 30, 1000, water);
  assert.ok(Math.abs(deeper.path - 512) < 1e-9 && deeper.seen, JSON.stringify(deeper));
  // Toward the void with nothing behind: deep.
  assert.equal(waterPath([x0 + 128, y0, 25], [0, 1, 0], 30, Infinity, water).seen, false);
  // Climbing, the path ends at the water's top plane, where the ray leaves into the air (no refraction, no total internal reflection): what is
  // drawn beyond shows, or the sky along the ray where nothing is.
  const rising = waterPath([x0, y0 + 128, 29], [Math.SQRT1_2, 0, Math.SQRT1_2], 30, 50, water);
  assert.ok(Math.abs(rising.path - Math.SQRT2) < 1e-9 && rising.seen && !rising.sky, JSON.stringify(rising));
  // Into a pane from below the surface: a 2 m layer climbing at 5 degrees is about 23 m of water, tinted, not deep; nothing above it shows the sky.
  const slope = 5 * Math.PI / 180, climb = [Math.cos(slope), 0, Math.sin(slope)];
  const below = waterPath([x0, y0 + 128, 28], climb, 30, Infinity, water);
  assert.ok(Math.abs(below.path - 2 / Math.sin(slope)) < 1e-9 && below.seen && below.sky && below.exit === 'top', JSON.stringify(below));
  // A pane sits on the edge: the step PANE_STEP along the ray picks the column it opens into.
  assert.ok(PANE_STEP > 0 && PANE_STEP < 0.25);
  // A long walk through water ends deep.
  assert.deepEqual(waterPath([x0 + 1, y0 + 1, 10], [1, 0, 0], 30, Infinity, () => 30), {path: Infinity, seen: false, sky: false, exit: 'deep'});
  assert.ok(WALK_COLUMNS >= 4);
});

test('the water pass\'s GLSL takes its constants from the mirror and declares what the plumbing sets', () => {
  for (const pane of [false, true]) {
    const text = fragmentShader(pane);
    assert.ok(!text.includes('$' + '{'), 'every placeholder was filled');
    assert.equal(text.includes('#define PANE 1'), pane);
    assert.ok(text.includes(`uniform float u_glintVar[${GLINT_LEVELS}];`) && text.includes('uniform float u_glintLevels;'), 'the lost-variance table');
    assert.ok(text.includes('w_glitter(normalize(wg), -v, t1.xyz, t2.rgb, t1.w, alphaG) * t3.rgb * (lit * u_sun)') && !text.includes('1.0 - vdu'), 'the glitter on the wave normal with the open sea\'s slope (W3), not flattened toward up');
    assert.ok(text.includes(`const float GLINT_SLOPE = ${GLINT_SLOPE};`) && text.includes('uniform float u_sun;') && text.includes('PANE_GLINT * u_sun'), 'the glitter\'s slope and the sun switch (W3)');
    assert.ok(text.includes('u_mode > 2.5'), 'the glint diagnostic view');
    assert.match(text, new RegExp(`const int WALK_COLUMNS = ${WALK_COLUMNS};`));
    assert.match(text, new RegExp(`const float MAX_PATH = ${MAX_PATH}\\.0;`));
    assert.match(text, new RegExp(`const float IOR = ${IOR};`));
    assert.match(text, new RegExp(`const int MARCH_STEPS = ${MARCH_STEPS};`));
    assert.match(text, new RegExp(`const int REFINE_STEPS = ${REFINE_STEPS};`));
    assert.match(text, new RegExp(`const float MARCH_REACH = ${MARCH_REACH}\\.0;`));
    assert.match(text, new RegExp(`const float MARCH_THICKNESS = ${MARCH_THICKNESS};`));
    assert.match(text, new RegExp(`const float MARCH_THICKNESS_SHARE = ${MARCH_THICKNESS_SHARE};`));
    assert.match(text, new RegExp(`const float PLANE_TOLERANCE = ${PLANE_TOLERANCE};`));
    assert.match(text, new RegExp(`const float PLANE_TOLERANCE_SHARE = ${PLANE_TOLERANCE_SHARE};`));
    assert.match(text, new RegExp(`const float REFRACT_SLOPE = ${REFRACT_SLOPE}(\\.0)?;`));
    assert.match(text, new RegExp(`const float MIN_FORWARD = ${MIN_FORWARD};`));
    assert.match(text, new RegExp(`const float MENISCUS = ${MENISCUS};`));
    assert.match(text, new RegExp(`const float PANE_REFLECT_CAP = ${PANE_REFLECT_CAP}\\.0;`));
    assert.match(text, new RegExp(`const float PANE_GLINT = ${PANE_GLINT};`));
    // The pass-through behind the opaque scene uses the engine's depth tolerance.
    assert.ok(text.includes('float depthTolerance(float z, vec2 nearFar, float reversed)') && text.includes('sceneZ < fragZ - depthTolerance(fragZ, u_nearFar, u_reversed)'));
    // One ray (owner 2026-12-16): the walk, the colour and the sky all follow the followed ray.
    assert.ok(text.includes('pathInWater(p, dir, top, scene, seen, sky, exitKind)') && text.includes('shows == SHOW_SKY ? w_skyOf(shownDir)')
      && text.includes('vec4 sampled = airSample ? texture(sceneColor, at) : texture(refrColor, at);'), 'one ray');
    // A region's water reads A in the water (refrColor and refrDepth name A's textures), finds structures in its plane's field, and marches
    // nothing for them; the second bend marches A in the air, and a totally reflected ray A where its bed trace leaves the tile.
    assert.ok(text.includes('#define refrColor sceneColor') && text.includes('#define refrDepth sceneDepth') && !/uniform [a-z0-9]+ (refrColor|refrDepth|u_refrOn);/.test(text),
      'a region\'s water has no refraction source of its own (the samplers stay within 16)');
    assert.ok(!text.includes('marchRay(refrDepth, vEye, fragZ, tEye, rate, span,') && !text.includes('STRUCTURE_STEPS, STRUCTURE_REFINE') && text.includes('marchRay(sceneDepth, erEye, ez, bEye,')
      && text.includes('marchRay(refrDepth, erEye, ez, bEye,'), 'no screen-space march for what stands in the water');
    assert.ok(text.includes('traceField(p, t, top, bKind == B_HIT || bedPast == PAST_MIRROR ? bS : fKind == B_HIT ? fS : limit, sS, sT, sN) == F_HIT')
      && text.includes('traceField(e, b, top, b2 == B_HIT ? b2S : bedLimit(e, b, top), s2, t2, n2) == F_HIT') && text.includes('behind = fieldColour(fieldAt, fieldN, fieldQ);')
      && new RegExp(`const int FIELD_COARSE = ${FIELD_COARSE};`).test(text) && new RegExp(`const int FIELD_CELLS = ${FIELD_CELLS};`).test(text)
      && new RegExp(`const float SIDE_AMBIENT = ${SIDE_AMBIENT};`).test(text) && new RegExp(`const int FIELD_NORMAL_REACH = ${FIELD_NORMAL_REACH};`).test(text), 'the structure field in the bent and the totally reflected ray');
    for (const name of ['u_fieldTop', 'u_fieldColumns', 'u_fieldCoarse', 'u_field', 'u_fieldFar', 'u_fieldLo', 'u_fieldHi']) assert.match(text, new RegExp(`uniform [A-Za-z0-9]+ ${name};`), name);
    assert.ok(new RegExp(`const float EDGE_FADE = ${EDGE_FADE};`).test(text));
    // The march and its bisections: MARCH_STEPS and REFINE_STEPS alone, STRUCTURE_STEPS and STRUCTURE_REFINE beside the bed trace.
    assert.ok(/for \(int k = 1; k <= steps; k\+\+\)/.test(text) && /for \(int j = 0; j < refine; j\+\+\)/.test(text)
      && text.includes('marchWith(depth, origin, originZ, dir, rate, span, MARCH_STEPS, REFINE_STEPS,'), 'the march and its bisections');
    assert.ok(text.includes('e.z + planeTolerance(') && text.includes('1.0 - IOR * IOR * (1.0 - c2 * c2)') && text.includes('oceanSeen(voidLook, shownDir, shownAt)'),
      'the above-plane rule, the second bend and the ocean beyond a face');
    // The march reads the depth at level 0 (its reads sit in loops and branches).
    assert.ok(text.includes('textureLod(depth, s, 0.0)') && !/texture\((sceneDepth|refrDepth|depth), (su|suv|mu)\)/.test(text), 'explicit-level depth reads');
    for (const name of ['sceneColor', 'sceneDepth', 'u_lookTex', 'u_waterTex', 'u_regionTex', 'u_cellTex', 'u_skyTex', 'u_normal', 'u_propTex', 'u_shareTex', 'u_litMask', 'u_sunMask', 'u_nearFar',
      'u_reversed', 'u_res', 'u_tan', 'u_eyeToGrid', 'u_camLocal', 'u_camRegion', 'u_window', 'u_void', 'u_voidCol', 'u_phase', 'u_layer0', 'u_layer1',
      'u_layer2', 'u_refract', 'u_mode']) assert.match(text, new RegExp(`uniform [A-Za-z0-9]+ ${name};`), name);
    assert.ok(text.includes('out vec4 fragColor;') && !text.includes('czm_') && !text.includes('`'), 'no engine names or stray quotes');
    // Occlusion is the hardware depth test against the opaque depth the engine primes (early depth testing): the shader never discards.
    assert.ok(!/\bdiscard\b/.test(text), 'no discard');
    // The depth decode is the haze pass's (and viewDepth's).
    assert.ok(text.includes('n * f / (r * (f - n) + n)') && text.includes('2.0 * n * f / ((f + n) - z * (f - n))'));
    // A pane reads no waves at its face and no property texture (only the surface's waves where a ray leaves through the top plane, exitNormalAt); its face
    // normal and the position's derivatives come from the screen derivatives before any branch.
    const main = text.slice(text.indexOf('void main()'));
    assert.ok(main.includes('#ifdef PANE') && main.indexOf('w_wave(') > main.indexOf('#else'), 'the waves are the surface\'s only');
    assert.ok(main.indexOf('dFdx(g)') < main.indexOf('return;') && main.indexOf('dFdx(p.xy)') < main.indexOf('return;'), 'derivatives in uniform control flow');
    assert.equal(main.includes('w_fresnel(-dot(v, face))'), true);
  }
  assert.ok(VERTEX_SHADER.includes('in vec2 uv;') && VERTEX_SHADER.includes('out vec3 vEye;'));
  // On again with the bed trace: ?refraction=off or anax3d.setRefraction(false) draws the unbent ray.
  assert.equal(REFRACTION_ON, 1);
  // The bed trace: its constants, its loops, the bed's height from the property texture's depth, the drape at the hit, and the nearer of
  // the bed's hit and a structure's (a surface's and a pane's, and the reflected ray's); the ocean has no bed.
  for (const kind of ['surface', 'pane']) {
    const text = fragmentShader(kind);
    assert.match(text, new RegExp(`const int BED_STEPS = ${BED_STEPS};`));
    assert.match(text, new RegExp(`const int BED_REFINE = ${BED_REFINE};`));
    assert.match(text, new RegExp(`const float BED_MAX_PATH = ${BED_MAX_PATH}\\.0;`));
    assert.doesNotMatch(text, /STRUCTURE_(LIFT|STEPS|REFINE)/, "the screen-space structure march is gone");
    assert.ok(/for \(int k = 1; k <= steps; k\+\+\) \{\n    float f = float\(k\) \/ float\(steps\), sk/.test(text) && /for \(int j = 0; j < BED_REFINE; j\+\+\)/.test(text), 'the bed trace and its bisections');
    // The tile's own depth range (ADR 0076 amended 2026-12-21): the bed, the ray's limit, the steps, the caustics' depth and the diagnostic all read it.
    assert.ok(text.includes('float bedRange() { return u_depthRange > 0.0 ? u_depthRange : DEPTH_RANGE; }')
      && text.includes('return u_depthRange > 0.0 || c < UNKNOWN_CODE ? bedRange() * c * c : UNKNOWN_DEPTH;')
      && text.includes('return bedDepthOf(textureLod(u_propTex, bedUv(bedPast == PAST_MIRROR ? foldedIn(xy) : xy), 0.0).r)') && text.includes('float bedHeight(vec2 xy, float top) { return top - bedDepthAt(xy); }') && text.includes('(start.z - (top - bedRange()) + 0.01)'), 'the bed from the depth code');
    assert.equal(text.replace(/\/\/.*/g, '').match(/DEPTH_RANGE/g).length, 3, 'nothing else assumes 64 m: the constant, the default range and the steps\' ratio');
    for (const [name, value] of Object.entries({UNKNOWN_CODE: water.UNKNOWN_CODE, UNKNOWN_DEPTH: `${water.UNKNOWN_DEPTH}.0`, BED_MOST_STEPS: water.BED_MOST_STEPS})) {
      assert.ok(text.includes(` ${name} = ${value};`), name);
    }
    assert.ok(text.includes('int steps = clamp(int(ceil(float(BED_STEPS) * sqrt(ratio))), BED_STEPS, BED_MOST_STEPS);') && text.includes('BED_MAX_PATH * ratio'), 'the steps');
    // A bed of unknown depth: the unbent ray, before the field is asked, and refraction off's own exit from the water.
    assert.ok(text.includes('if (bKind == B_UNKNOWN || fKind == B_UNKNOWN) { traced = true; bedUnknown = true; }') && text.includes('else if (!on || bedUnknown) {')
      && text.includes('b2 != B_EXIT && b2 != B_UNKNOWN'), 'the unknown bed');
    assert.match(text, /uniform float u_depthRange;/);
    assert.match(text, new RegExp(`const float EXIT_FADE = ${EXIT_FADE}\\.0;`));
    assert.ok(text.includes('int kind = traceBed(p, t, top, limit, turn == 0, metAt, met);') && text.includes('traceBed(e, b, top, bedLimit(e, b, top), true, b2S, b2Q)'), 'both rays traced');
    // The edge fade: the bed read on past the tile's edge, mixed with the unbent ray's pixel by its share (after the field's trace).
    assert.ok(text.includes('exitShare(fQ)')
      && text.includes('behind = mix(behind, bedSeen, bedShare);'), 'the edge fade');
    assert.ok(!text.includes('structureFirst(') && text.includes('textureGrad(u_bedTex, bedUv(foldedIn(bedXY))'), 'the field replaces the nearer-structure rule; the drape');
    for (const name of ['u_bedTex', 'u_tile']) assert.match(text, new RegExp(`uniform [A-Za-z0-9]+ ${name};`), name);
  }
  assert.ok(!fragmentShader('ocean').includes('traceBed') && !fragmentShader('ocean').includes('u_bedTex'), 'the ocean is bottomless: no bed');
});

// The bend's share. The plane's eased share and the screen-edge fade mix the bent ray with the unbent one: direction, scene distance and
// the camera ray shown, so the view slides between them; the march in the water reads the clipped source (sceneBelow), the air the whole scene.
test('the bend is mixed with the unbent ray by the plane\'s share and the edge fade, and the water reads the scene below its plane', () => {
  assert.equal(edgeFade(0.5, 0.5), 1);
  assert.equal(edgeFade(0, 0.5), 0);
  assert.equal(edgeFade(0.5, 1), 0);
  assert.ok(edgeFade(EDGE_FADE / 2, 0.5) > 0 && edgeFade(EDGE_FADE / 2, 0.5) < 1);
  // A bed 10 m below the eye's water, seen 30 degrees down: the march meets it.
  const forward = [0, Math.cos(0.5), -Math.sin(0.5)], view = [0, Math.cos(0.6), -Math.sin(0.6)];
  const sceneAlong = dir => dir[2] < 0 ? (-15 / dir[2]) * (dir[0] * forward[0] + dir[1] * forward[1] + dir[2] * forward[2]) : Infinity;
  const distance = -5 / view[2], fragZ = distance * (view[1] * forward[1] + view[2] * forward[2]);
  const input = {view, distance, forward, normal: [0, 0, 1], pane: false, sceneZ: sceneAlong(view), top: -5, on: 1};
  const full = refractedRay(input, sceneAlong), none = refractedRay({...input, share: 0}, sceneAlong), half = refractedRay({...input, share: 0.5}, sceneAlong);
  assert.equal(full.reason, 'hit');
  assert.ok(full.refracted && !none.refracted && half.refracted);
  for (let k = 0; k < 3; k++) assert.ok(Math.abs(none.dir[k] - view[k]) < 1e-12 && Math.abs(none.sample[k] - view[k]) < 1e-12);
  assert.ok(Math.abs(none.scene - Math.max(distance * (input.sceneZ / fragZ - 1), 0)) < 1e-9);
  assert.ok(half.scene > Math.min(full.scene, none.scene) && half.scene < Math.max(full.scene, none.scene));
  const faded = refractedRay({...input, fade: () => 0}, sceneAlong);
  assert.deepEqual(faded.dir.map(c => +c.toFixed(12)), view.map(c => +c.toFixed(12)));
  // followWater reads sceneBelow in the water: a plank above the plane that sceneAlong would show is not met.
  const eye = [0, 0, 25], plank = dir => Math.min(sceneAlong(dir), 40);
  const scene = {sceneAlong: plank, sceneBelow: sceneAlong, waterIn: () => 20, exitNormal: () => [0, 0, 1], voidAt: () => false};
  const followed = followWater({...input, eye, top: 20, ocean: null}, scene);
  assert.equal(followed.ray.reason, 'hit');
});

// A fix (owner 2026-12-16): Snell's law at the surface and the panes, the followed ray, and the pane's surface.
const rectHit = r => dir => {
  const dn = dir[0] * r.normal[0] + dir[1] * r.normal[1] + dir[2] * r.normal[2];
  if (dn === 0) return Infinity;
  const t = r.offset / dn;
  if (!(t > 0)) return Infinity;
  const x = dir.map(c => c * t), e = 1e-9;
  return x.every((c, i) => c >= r.min[i] - e && c <= r.max[i] + e) ? t : Infinity;
};
const sceneOf = (rects, forward) => dir => {
  let t = Infinity;
  for (const r of rects) t = Math.min(t, rectHit(r)(dir));
  return Number.isFinite(t) ? t * (dir[0] * forward[0] + dir[1] * forward[1] + dir[2] * forward[2]) : Infinity;
};

const screenOf = (scene, around, cone) => cone === null || cone === undefined ? scene : dir => dir[0] * around[0] + dir[1] * around[1] + dir[2] * around[2] < cone ? NaN : scene(dir);

test('the followed ray matches the C# reference for every golden case: the march to a hit, above the plane, off the screen, past a pit\'s rim', () => {
  const kinds = {surface: 0, pane: 0, above: 0, offscreen: 0, pit: 0}, reasons = {};
  let worst = 0, nothing = 0;
  for (const c of golden.refraction) {
    const along = screenOf(sceneOf(c.rects, c.forward), c.view, c.cone);
    const r = refractedRay({view: c.view, distance: c.distance, forward: c.forward, normal: c.normal, pane: c.pane, sceneZ: along(c.view)}, along);
    assert.equal(r.refracted, c.refracted, JSON.stringify(c));
    assert.equal(r.reason, c.reason, JSON.stringify(c));
    const scene = c.scene === null ? Infinity : c.scene;
    assert.equal(Number.isFinite(r.scene), Number.isFinite(scene));
    if (Number.isFinite(scene)) worst = Math.max(worst, Math.abs(r.scene - scene) / Math.max(1, scene)); else nothing++;
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(r.dir[i] - c.dir[i]), Math.abs(r.sample[i] - c.sample[i]));
    kinds[c.kind]++;
    reasons[c.reason] = (reasons[c.reason] ?? 0) + 1;
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(kinds.surface >= 12 && kinds.pane >= 8 && kinds.above >= 4 && kinds.offscreen >= 3 && kinds.pit >= 4 && nothing >= 2, JSON.stringify({...kinds, nothing}));
  assert.ok(reasons.hit >= 20 && reasons.above >= 4 && reasons.offscreen >= 3, JSON.stringify(reasons));
  assert.ok(golden.refraction.filter(c => c.kind !== 'surface' && c.kind !== 'pane').every(c => !c.refracted), 'rejected marches follow the unbent ray');
});

test('the second bend matches the C# reference: Snell\'s law out of the water, total internal reflection beyond the critical angle', () => {
  let worst = 0, reflected = 0;
  for (const c of golden.leave) {
    const r = leaveWater(c.t, c.normal);
    assert.equal(r.reflected, c.reflected, JSON.stringify(c));
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(r.dir[i] - c.dir[i]));
    if (r.reflected) reflected++;
  }
  assert.ok(worst <= 1e-12, `worst difference ${worst}`);
  assert.ok(reflected >= 6 && golden.leave.length - reflected >= 6);
  // Bent in at the surface and out again: the ray it was.
  const air = [0.4, 0.2, -0.894427191], n = [0.1, -0.05, 0.99373];
  const unitN = n.map(c => c / Math.hypot(...n)), airUnit = air.map(c => c / Math.hypot(...air));
  const back = leaveWater(refract(airUnit, unitN).map(c => -c), unitN);
  assert.ok(!back.reflected && back.dir.every((c, i) => Math.abs(c + airUnit[i]) < 1e-12));
});

test('the whole followed path matches the C# reference: a march hit, the second bend into the air, total internal reflection, the ocean beyond a face', () => {
  const kinds = {}, behinds = {};
  let worst = 0;
  for (const c of golden.followed) {
    const along = sceneOf(c.rects, c.forward);
    const columns = new Map(c.columns.map(k => [`${k.x},${k.y}`, k.water]));
    const ocean = c.ocean === null ? null : c.ocean;
    const r = followWater({view: c.view, distance: c.distance, forward: c.forward, normal: c.normal, pane: c.pane, sceneZ: along(c.view), eye: c.eye, top: c.top, ocean},
      {sceneAlong: along, waterIn: (x, y) => columns.get(`${x},${y}`) ?? ocean, exitNormal: () => c.exitNormal, voidAt: (x, y) => !columns.has(`${x},${y}`)});
    const behind = r.behind === null ? 'none' : r.behind.sample ? 'sample' : r.behind.sky ? 'sky' : 'ocean';
    assert.equal(behind, c.behind, JSON.stringify(c));
    assert.deepEqual([r.seen, r.ray.reason, Boolean(r.bend), Boolean(r.bend?.reflected)], [c.seen, c.reason, c.bent, c.reflected], JSON.stringify(c));
    assert.equal(Number.isFinite(r.path), c.path !== null);
    if (c.path !== null) worst = Math.max(worst, Math.abs(r.path - c.path) / Math.max(1, c.path));
    const vector = behind === 'sample' ? r.behind.sample : behind === 'sky' ? r.behind.sky : behind === 'ocean' ? r.behind.ocean.dir : null;
    const expected = behind === 'sample' ? c.sample : c.dir;
    if (vector) for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(vector[i] - expected[i]));
    if (behind === 'ocean') worst = Math.max(worst, Math.abs(r.behind.ocean.distance - c.oceanDistance) / c.oceanDistance);
    kinds[c.kind] = (kinds[c.kind] ?? 0) + 1;
    behinds[behind] = (behinds[behind] ?? 0) + 1;
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(kinds.hit >= 3 && kinds.exit >= 3 && kinds.tir >= 3 && kinds.ocean >= 3, JSON.stringify(kinds));
  assert.ok(behinds.sample >= 3 && behinds.sky >= 1 && behinds.ocean >= 2, JSON.stringify(behinds));
  assert.ok(golden.followed.filter(c => c.kind === 'tir').every(c => c.reflected) && golden.followed.filter(c => c.kind === 'exit').every(c => c.bent && !c.reflected));
  // The ocean seen beyond a face is the ocean's own shading (flat waves, bottomless, lit) under the void's look.
  const voidLook = looks[golden.void];
  assert.deepEqual(oceanSeen([0.6, 0, -0.8], 70, voidLook, golden.sky),
    shadeOverScene({view: [0.6, 0, -0.8], distance: 70, path: null, lit: 1, behind: [1, 1, 1], w1: [0, 0, 1], w2: [0, 0, 1], w3: [0, 0, 1]}, voidLook, voidLook.water, voidLook, golden.sky));
});

// The bed trace over a tile's analytic bed (a base height with raised boxes): a bed hit, a structure nearer than the bed, a structure
// hidden behind an occluder above the water (the march is lost, the bed's hit stands), the edge fade where the trace leaves the tile, and total
// internal reflection onto the bed.
test('the bed trace matches the C# reference: the bed, a nearer structure, a hidden one, the edge fade, total internal reflection onto the bed', () => {
  const kinds = {};
  let worst = 0;
  const close = (a, b) => { for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(a[i] - b[i])); };
  for (const c of golden.bed) {
    const along = sceneOf(c.rects, c.forward);
    const bed = {x0: c.bed.x0, y0: c.bed.y0, size: c.bed.size, range: c.bed.range, heightAt: (x, y) => c.bed.boxes.reduce((h, b) => x >= b.x0 && x <= b.x1 && y >= b.y0 && y <= b.y1 ? Math.max(h, b.height) : h, c.bed.base)};
    const input = {view: c.view, distance: c.distance, forward: c.forward, normal: c.normal, pane: c.pane, sceneZ: along(c.view), eye: c.eye, top: c.top, ocean: null};
    const r = bedRay(input, along, bed);
    assert.deepEqual([r.reason, r.traced, r.refracted], [c.reason, c.traced, c.refracted], JSON.stringify(c));
    assert.equal(Number.isFinite(r.scene), c.scene !== null);
    if (c.scene !== null) worst = Math.max(worst, Math.abs(r.scene - c.scene) / Math.max(1, c.scene));
    close(r.dir, c.dir);
    close(r.sample, c.sample);
    worst = Math.max(worst, Math.abs((r.share ?? 1) - c.share));
    assert.equal(Boolean(r.bed), c.bedPoint !== null);
    if (r.bed) close(r.bed, c.bedPoint);
    const columns = new Map(c.columns.map(k => [`${k.x},${k.y}`, k.water]));
    const f = followWater(input, {sceneAlong: along, bed, waterIn: (x, y) => columns.get(`${x},${y}`) ?? null, exitNormal: () => c.exitNormal,
      voidAt: (x, y) => !columns.has(`${x},${y}`)});
    const behind = f.behind === null ? 'none' : f.behind.bed ? 'bed' : f.behind.sample ? 'sample' : f.behind.sky ? 'sky' : 'ocean';
    assert.deepEqual([behind, f.seen, Boolean(f.bend?.reflected)], [c.followed.behind, c.followed.seen, c.followed.reflected], JSON.stringify(c));
    assert.equal(Number.isFinite(f.path), c.followed.path !== null);
    if (c.followed.path !== null) worst = Math.max(worst, Math.abs(f.path - c.followed.path) / Math.max(1, c.followed.path));
    if (behind === 'bed') {
      close(f.behind.bed, c.followed.bedPoint);
      worst = Math.max(worst, Math.abs((f.behind.share ?? 1) - c.followed.share));
      if (f.behind.share !== undefined) close(f.behind.sample, c.followed.sample);
    }
    if (behind === 'sample') close(f.behind.sample, c.followed.sample);
    kinds[c.kind] = (kinds[c.kind] ?? 0) + 1;
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(kinds.deep >= 5 && kinds.unknown >= 6, JSON.stringify(kinds));
  assert.ok(kinds.bed >= 3 && kinds.structure >= 3 && kinds.hidden >= 3 && kinds.exit >= 3 && kinds.tir >= 2, JSON.stringify(kinds));
  assert.ok(golden.bed.filter(c => c.kind === 'hidden').every(c => c.reason === 'bed'), 'a hidden structure leaves the bed standing');
  const shares = golden.bed.filter(c => c.kind === 'exit').map(c => c.share);
  assert.ok(shares.some(s => s > 0 && s < 1) && shares.some(s => s === 0), 'the edge fade');
  // The trace's pieces: the limit going down, up and level; a structure lying on the bed is the bed.
  const flat = {x0: 0, y0: 0, size: 100, heightAt: () => 0};
  assert.ok(Math.abs(bedLimit([5, 5, 10], [0, 0, -1], 10) - 64.01) < 1e-9);
  assert.equal(bedLimit([5, 5, 6], [0, 0, 1], 10), 4);
  assert.equal(bedLimit([5, 5, 6], [1, 0, 0], 10), Infinity);
  const down = traceBed([50, 50, 10], [0.6, 0, -0.8], flat, 100);
  assert.equal(down.kind, 'hit');
  assert.ok(Math.abs(down.s - 12.5) < 1e-9 && Math.abs(down.point[2]) < 1e-9);
  assert.equal(traceBed([99, 50, 10], [0.6, 0, -0.8], flat, 100).kind, 'exit');
  assert.equal(traceBed([99, 50, 10], [0.6, 0, -0.8], flat, 100, false).kind, 'hit');
  assert.ok(!structureFirst(5, [50, 50, STRUCTURE_LIFT / 2], down, flat) && structureFirst(5, [50, 50, 1], down, flat) && !structureFirst(20, [50, 50, 1], down, flat));
  assert.ok(exitShare([100, 50, 0], flat) === 1 && exitShare([100 + EXIT_FADE, 50, 0], flat) === 0);
  assert.ok(STRUCTURE_STEPS >= 2 && STRUCTURE_STEPS <= MARCH_STEPS && STRUCTURE_REFINE >= 1 && BED_STEPS >= 8 && BED_REFINE >= 3 && BED_MAX_PATH >= 256);
});

// ADR 0076 amended 2026-12-21: water deeper than 64 m. The tile states the range its depth codes are in; the page traced every bed as if 64 m were the most.
const codeOf = (depth, range) => Math.round(255 * Math.sqrt(Math.min(Math.max(depth, 0), range) / range)) / 255;
test('a bed about 245 m under the water is met at its true floor, by rays from above and through a pane', () => {
  const top = 255, range = 251, floor = (x, y) => 9 + 5 * Math.sin(x / 9) * Math.cos(y / 13);
  // As the shader reads it: the code of a 1024 x 1024 property texture's texel, in the tile's range.
  const texel = c => (Math.floor(c * 4) + 0.5) / 4;
  const bed = {x0: 0, y0: 0, size: 256, range, heightAt: (x, y) => top - water.bedDepth(codeOf(top - floor(texel(x), texel(y)), range), range)};
  const unitOf = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
  let rays = 0, worst = 0;
  for (let a = 0; a < 24; a++) {
    for (const down of [0.75, 1, 2, 6]) {
      const dir = unitOf([Math.cos(a), Math.sin(a), -down]), start = [128, 128, top], hit = traceBed(start, dir, bed, bedLimit(start, dir, top, range), false);
      assert.equal(hit.kind, 'hit');
      const [x, y, z] = hit.point, clampTo = c => Math.min(Math.max(c, 0), 256);
      worst = Math.max(worst, Math.abs(z - floor(clampTo(x), clampTo(y))));
      rays++;
    }
  }
  // Half a code at the bottom of a 251 m range is about 1 m.
  assert.ok(rays === 96 && worst < 1.6, `worst ${worst} m from the floor over ${rays} rays`);
  // A pane's ray 120 m down, level enough to run the tile, still finds the floor or leaves the tile; in a parent tile it is met past 512 m.
  const flat = {x0: 0, y0: 0, size: 2048, range, heightAt: () => 4}, slope = unitOf([1, 0, -0.35]), from = [0, 700, 250];
  const far = traceBed(from, slope, flat, bedLimit(from, slope, top, range));
  assert.equal(far.kind, 'hit');
  assert.ok(far.s > BED_MAX_PATH && Math.abs(far.point[2] - 4) < 1e-6, JSON.stringify(far));
  // To 64 m the trace is what it was.
  assert.deepEqual([water.bedSteps(64), water.bedMaxPath(64), water.bedSteps(256), water.bedSteps(4096)], [BED_STEPS, BED_MAX_PATH, 2 * BED_STEPS, water.BED_MOST_STEPS]);
});

test('depth codes round trip over a tile\'s own range, and an unstated saturated code is of unknown depth', () => {
  for (const range of [64, 65, 251, 4096]) {
    for (let d = 0; d <= range; d += range / 97) {
      const step = range * (2 * Math.sqrt(d / range) + 1 / 255) / 255;
      assert.ok(Math.abs(water.depthOf(codeOf(d, range), range) - d) <= step, `${d} of ${range}`);
    }
    assert.equal(water.bedDepth(1, range), range);
  }
  assert.equal(water.bedDepth(1), water.UNKNOWN_DEPTH);
  assert.equal(water.bedDepth(254 / 255), water.depthOf(254 / 255));
});

test('an old tile\'s saturated bed is never a floor at 64 m: the ray is refraction off\'s, also where a structure field holds something', () => {
  const top = 255, unitOf = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
  // West of x = 128 the bed is 20 m down, east of it saturated (245 m, written by the old renderer).
  const bed = {x0: 0, y0: 0, size: 256, heightAt: x => top - water.bedDepth(x < 128 ? codeOf(20, 64) : 1)};
  const view = unitOf([0.2, 0.1, -1]), input = {view, distance: 10 / -view[2], forward: view, normal: [0, 0, 1], pane: false, sceneZ: 400, eye: [180, 100, top + 10], top, ocean: null};
  const field = {height: top, levels: [{x0: 0, y0: 0, texel: 1, n: 256}], box: {x0: 170, y0: 90, z0: 200, x1: 200, y1: 120, z1: 230},
    top: (level, i, j) => i >= 170 && i < 200 && j >= 90 && j < 120 ? 230 : -Infinity, bottom: () => 200};
  for (const f of [null, field]) {
    const ray = bedRay(input, () => 400, bed, f);
    assert.deepEqual([ray.reason, ray.refracted, ray.dir], ['unknown', false, view]);
    const scene = {sceneAlong: () => 400, bed, field: f, waterIn: () => top, exitNormal: () => [0, 0, 1], voidAt: () => false};
    const on = followWater(input, scene), off = followWater({...input, on: false}, scene);
    assert.deepEqual([on.path, on.seen, on.behind, on.bend], [off.path, off.seen, off.behind, off.bend]);
    assert.ok(on.path > 100, `the path runs to what was drawn, not to 64 m: ${on.path}`);
  }
  // A bed the code does hold is still met, bent; also by a ray that starts over the unknown part and runs onto it.
  const shallow = bedRay({...input, eye: [60, 100, top + 10]}, () => 400, bed);
  assert.equal(shallow.reason, 'bed');
  assert.ok(Math.abs(shallow.bed[2] - (top - 20)) < 0.3);
  const start = [130, 100, top], onto = unitOf([-1, 0, -0.5]);
  assert.equal(traceBed(start, onto, bed, bedLimit(start, onto, top)).kind, 'hit');
});

test('the pane\'s surface matches the C# reference for every golden case (Fresnel, faint specular, meniscus)', () => {
  assert.ok(golden.paneSurface.length >= 24);
  let worst = 0, meniscus = 0;
  for (const c of golden.paneSurface) {
    const look = looks[c.look];
    const target = shadeOverScene({view: c.view, distance: c.distance, path: c.path, lit: c.lit, behind: c.behind, w1: [0, 0, 1], w2: [0, 0, 1], w3: [0, 0, 1],
      pane: true, normal: c.normal, meniscus: c.meniscus}, look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(target[i] - c.target[i]));
    if (c.meniscus > 0) meniscus++;
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(meniscus >= 8);
});

test('Snell\'s law bends toward the normal, compresses what is seen through a pane, and the Fresnel reflectance rises to 1 at grazing', () => {
  const unit = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
  const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
  for (const [v, n] of [[unit([0.6, 0.1, -0.5]), [0, 0, 1]], [unit([0.9, 0.3, 0.1]), [-1, 0, 0]], [unit([0.2, -0.9, -0.3]), unit([0.1, 0.3, 1])]]) {
    const t = refract(v, n);
    assert.ok(Math.abs(Math.hypot(...t) - 1) < 1e-12);
    assert.ok(Math.abs(Math.hypot(...cross(v, n)) - IOR * Math.hypot(...cross(t, n))) < 1e-12, 'sin i = n sin t');
  }
  // A wall 60 m behind a west-facing pane seen at 30 degrees: met nearer the perpendicular (the inside looks closer and compressed).
  const a = Math.PI / 6, t = refract([Math.cos(a), Math.sin(a), 0], [-1, 0, 0]);
  assert.ok(t[1] / t[0] < Math.tan(a) * 0.8);
  const r0 = ((IOR - 1) / (IOR + 1)) ** 2;
  assert.ok(Math.abs(fresnel(1) - r0) < 1e-12 && Math.abs(fresnel(0) - 1) < 1e-12 && fresnel(0.3) > fresnel(0.6));
  assert.equal(meniscusWeight(0, 0.001), MENISCUS);
  assert.equal(meniscusWeight(MENISCUS_WIDTH, 0.001), 0);
  assert.ok(meniscusWeight(0.5, 1) > 0, 'never thinner than a pixel and a half');
  // The surface's refraction normal is the leaned wave normal that reflects the sky.
  const water = looks[0].water, w = [0.2, -0.1, 0.97];
  const n = surfaceNormal(w, w, w, water);
  assert.ok(Math.abs(Math.hypot(...n) - 1) < 1e-12 && n[2] > 0);
  // Off, or a bent ray that gains too little depth: the unbent ray.
  const along = () => 30;
  const off = refractedRay({view: [0, 0.6, -0.8], distance: 10, forward: [0, 0.6, -0.8], normal: [0, 0, 1], sceneZ: 30, on: 0}, along);
  assert.deepEqual([off.refracted, off.dir], [false, [0, 0.6, -0.8]]);
  assert.ok(MIN_FORWARD > 0 && MIN_FORWARD < 0.2 && MARCH_STEPS >= 4 && REFINE_STEPS >= 2 && REFRACT_SLOPE > 0 && REFRACT_SLOPE <= 1);
  // The refraction normal is the reflection's with its slope scaled.
  assert.ok(Math.abs(Math.hypot(...refractionNormal(w, w, w, water)) - 1) < 1e-12);
});

// ADR 0087: bed caustics. The independent check is a brute-force photon count through the same surface, written before the gain and
// sharing no code with it: the code-made normal map (a port of WaterNormalTexture.Rgb, byte for byte the published water-normal-5d2c625eee7ed22a.png
// when this was written), read bilinearly with repeat as the page's texture reads it at level 0, the three layers and the warp as the page combines
// them, leaned, and the sun's rays (jittered over the refracted disc of the sun) bent at each photon's own normal by Snell's law, run down to a flat bed
// and counted in bins.
function codeMadeNormalMap() {
  const size = 256, lattices = [4, 8, 16, 32], mask = (1n << 64n) - 1n;
  const lattice = (octave, x, y) => {
    let h = ((0x9E3779B97F4A7C15n * BigInt(octave + 1)) & mask) ^ ((BigInt(x) * 0xBF58476D1CE4E5B9n) & mask) ^ ((BigInt(y) * 0x94D049BB133111EBn) & mask);
    h ^= h >> 30n; h = (h * 0xBF58476D1CE4E5B9n) & mask; h ^= h >> 27n; h = (h * 0x94D049BB133111EBn) & mask; h ^= h >> 31n;
    return Number(h >> 11n) * (2 / 2 ** 53) - 1;
  };
  const smooth = t => t * t * t * (t * (t * 6 - 15) + 10);
  const height = new Float64Array(size * size);
  for (let o = 0, amplitude = 1; o < lattices.length; o++, amplitude *= 0.5) {
    const cells = lattices[o], step = size / cells, table = new Float64Array(cells * cells);
    for (let y = 0; y < cells; y++) for (let x = 0; x < cells; x++) table[y * cells + x] = lattice(o, x, y);
    const value = (x, y) => table[(((y % cells) + cells) % cells) * cells + (((x % cells) + cells) % cells)];
    for (let row = 0; row < size; row++) for (let column = 0; column < size; column++) {
      const gx = column / step, gy = row / step, x0 = Math.floor(gx), y0 = Math.floor(gy), fx = smooth(gx - x0), fy = smooth(gy - y0);
      const top = value(x0, y0) + (value(x0 + 1, y0) - value(x0, y0)) * fx, bottom = value(x0, y0 + 1) + (value(x0 + 1, y0 + 1) - value(x0, y0 + 1)) * fx;
      height[row * size + column] += amplitude * (top + (bottom - top) * fy);
    }
  }
  const at = (c, r) => height[((r + size) % size) * size + (c + size) % size];
  const east = new Float64Array(size * size), north = new Float64Array(size * size);
  let sum = 0;
  for (let row = 0; row < size; row++) for (let column = 0; column < size; column++) {
    const e = (at(column + 1, row) - at(column - 1, row)) / 2, n = (at(column, row - 1) - at(column, row + 1)) / 2;
    east[row * size + column] = e; north[row * size + column] = n; sum += e * e + n * n;
  }
  const scale = 0.15 / Math.sqrt(sum / (size * size)), rgb = new Uint8Array(size * size * 3);
  const byte = v => Math.min(Math.max(Math.round((v + 1) * 127.5), 0), 255);
  for (let i = 0; i < size * size; i++) {
    const nx = -east[i] * scale, ny = -north[i] * scale, l = Math.hypot(nx, ny, 1);
    rgb[3 * i] = byte(nx / l); rgb[3 * i + 1] = byte(ny / l); rgb[3 * i + 2] = byte(1 / l);
  }
  return {rgb, size};
}
/**
 * The page's leaned wave normal at a camera-region-local point, from the map's bytes alone (bilinear, repeat; v up: the image's top row at v = 1),
 * written into `out`.
 */
function pageSurface({rgb, size}, phases, lean) {
  const decoded = Float64Array.from(rgb, c => c / 255 * 2 - 1), weights = [0.5, 0.2, 0.3], w = new Float64Array(3);
  const read = (u, v) => {
    const x = u * size - 0.5, y = (1 - v) * size - 0.5, x0 = Math.floor(x), y0 = Math.floor(y), fx = x - x0, fy = y - y0;
    const i0 = ((x0 % size) + size) % size, i1 = (i0 + 1) % size, j0 = ((y0 % size) + size) % size, j1 = (j0 + 1) % size;
    for (let c = 0; c < 3; c++) {
      const a = decoded[(j0 * size + i0) * 3 + c], b = decoded[(j0 * size + i1) * 3 + c], d = decoded[(j1 * size + i0) * 3 + c], e = decoded[(j1 * size + i1) * 3 + c];
      const lower = a + (b - a) * fx;
      w[c] = lower + (d + (e - d) * fx - lower) * fy;
    }
  };
  return (x, y, out) => {
    let s0 = 0, s1 = 0, s2 = 0;
    const wx = x + (Math.cos(phases.warp[0] + 0.08 * x) + Math.sin(phases.warp[1] + 0.02 * y)) * 6;
    for (let i = 0; i < 3; i++) {
      read(phases.layers[i][0] + wx * LAYERS[i][0], phases.layers[i][1] + y * LAYERS[i][1]);
      s0 += weights[i] * w[0]; s1 += weights[i] * w[1]; s2 += weights[i] * w[2];
    }
    const n0 = s0 * lean[0], n1 = s1 * lean[1], l = Math.hypot(n0, n1, s2);
    out[0] = n0 / l; out[1] = n1 / l; out[2] = s2 / l;
    return out;
  };
}

/**
 * The photon count: the irradiance on a flat bed `depth` metres down over the square [x0, x0 + side]^2 in `bins` x `bins` bins, relative to a flat
 * surface's (photons start on a stratified jittered grid, `per` to a bin's side, over the square's preimage and a margin; each one's direction is
 * jittered over the sun's disc, 0.25 degrees in radius in the air). `normalAt(x, y, out)` returns the unit normal.
 */
function photonCount({normalAt, sun, depth, x0, y0, side, bins, per, seed = 7, discDegrees = 0.25}) {
  let s = seed;
  const random = () => { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; return s / 4294967296; };
  const eta = 1 / 1.333;
  const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
  const unitOf = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
  const cr = Math.sqrt(1 - eta * eta * (1 - sun[2] * sun[2]));
  const margin = 0.6 + 0.3 * depth, cell = side / bins, step = cell / per;
  const sx0 = x0 + eta * sun[0] * depth / cr - margin, sy0 = y0 + eta * sun[1] * depth / cr - margin, n = Math.ceil((side + 2 * margin) / step);
  const e1 = unitOf(cross(sun, Math.abs(sun[2]) < 0.9 ? [0, 0, 1] : [1, 0, 0])), e2 = cross(sun, e1), disc = discDegrees * Math.PI / 180;
  const counts = new Float64Array(bins * bins), out = [0, 0, 1];
  for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) {
    const x = sx0 + (i + random()) * step, y = sy0 + (j + random()) * step, r = disc * Math.sqrt(random()), a = 2 * Math.PI * random();
    let l0 = sun[0] + (e1[0] * Math.cos(a) + e2[0] * Math.sin(a)) * r, l1 = sun[1] + (e1[1] * Math.cos(a) + e2[1] * Math.sin(a)) * r;
    let l2 = sun[2] + (e1[2] * Math.cos(a) + e2[2] * Math.sin(a)) * r;
    const ll = Math.hypot(l0, l1, l2);
    l0 /= ll; l1 /= ll; l2 /= ll;
    const nn = normalAt(x, y, out);
    const c = l0 * nn[0] + l1 * nn[1] + l2 * nn[2], k = 1 - eta * eta * (1 - c * c);
    if (k < 0) continue;
    const b = eta * c - Math.sqrt(k), t0 = -eta * l0 + b * nn[0], t1 = -eta * l1 + b * nn[1], t2 = -eta * l2 + b * nn[2];
    if (!(t2 < 0)) continue;
    const bi = Math.floor((x + t0 * depth / -t2 - x0) / cell), bj = Math.floor((y + t1 * depth / -t2 - y0) / cell);
    if (bi >= 0 && bj >= 0 && bi < bins && bj < bins) counts[bj * bins + bi] += 1 / (per * per);
  }
  return counts;
}

const sunToward = (elevation, azimuth = 30) => {
  const e = elevation * Math.PI / 180, a = azimuth * Math.PI / 180;
  return [Math.cos(e) * Math.sin(a), Math.cos(e) * Math.cos(a), Math.sin(e)];
};
const meanOf = a => a.reduce((s, v) => s + v, 0) / a.length;

test('the photon count conserves the light and is 1 under a flat surface (the reference of the bed caustics)', () => {
  const flat = () => [0, 0, 1];
  // (A point sun here: a bin's count then varies only by the strata its edges cut, about 1 % at 24 strata a side.)
  for (const elevation of [73.3, 30]) {
    const counts = photonCount({normalAt: flat, sun: sunToward(elevation), depth: 5, x0: 10, y0: 10, side: 1, bins: 10, per: 24, discDegrees: 0});
    assert.ok(counts.every(c => Math.abs(c - 1) < 0.05) && Math.abs(meanOf(counts) - 1) < 0.005, `flat water lights the bed evenly: ${[Math.min(...counts), Math.max(...counts)]}`);
  }
  // A tilted flat surface moves the light and keeps it: every bin still 1.
  const tilted = () => { const n = [0.05, -0.03, 1], l = Math.hypot(...n); return n.map(c => c / l); };
  const moved = photonCount({normalAt: tilted, sun: sunToward(60), depth: 5, x0: 10, y0: 10, side: 1, bins: 10, per: 24, discDegrees: 0});
  assert.ok(moved.every(c => Math.abs(c - 1) < 0.05) && Math.abs(meanOf(moved) - 1) < 0.005);
});

// ADR 0087: the caustics as per-layer photon patterns, judged on the look: against the photon count through all three
// layers (the bed caustics' reference), the intensity statistics of the bed over six 3 m patches of region 1021,1001 in 2.5 cm bins: the share of light in the
// brightest 10 % of the area, the skew, the standard deviation, and the cell size (two autocorrelation lengths: where the autocorrelation falls to 1/e,
// and where the autocorrelation of the field less its 1.2 m box mean falls to 0.1, so the broad layers' swells do not set it).
const STAT_PATCHES = [[20, 30], [61, 118], [143, 47], [97, 201], [212, 160], [180, 240]], STAT_SIDE = 3, STAT_BINS = 120, STAT_CELL = STAT_SIDE / STAT_BINS;
const STAT_SUNS = [73.3, 30], STAT_DEPTHS = [1, 2, 5, 10], STAT_HIGH_PASS = 1.2;
const statPhases = wavePhases(1021, 1001), statMap = codeMadeNormalMap();

function autocorrelation(a, bins, maxLag) {
  const n = a.length, m = meanOf(a);
  let v2 = 0;
  for (const v of a) v2 += (v - m) ** 2;
  v2 /= n;
  const sum = new Float64Array(maxLag + 1), count = new Float64Array(maxLag + 1);
  for (let dy = -maxLag; dy <= maxLag; dy++) for (let dx = 0; dx <= maxLag; dx++) {
    const r = Math.round(Math.hypot(dx, dy));
    if (r > maxLag) continue;
    let s = 0, c = 0;
    for (let y = Math.max(0, -dy); y < Math.min(bins, bins - dy); y += 2) for (let x = 0; x < bins - dx; x += 2) { s += (a[y * bins + x] - m) * (a[(y + dy) * bins + x + dx] - m); c++; }
    sum[r] += s / c;
    count[r]++;
  }
  return Array.from(sum, (s, r) => s / count[r] / v2);
}
const crossing = (ac, level, cell) => {
  for (let r = 1; r < ac.length; r++) if (ac[r] < level) return (r - 1 + (ac[r - 1] - level) / (ac[r - 1] - ac[r])) * cell;
  return NaN;
};
function highPassed(a, bins, cell) {
  const r = Math.max(1, Math.round(STAT_HIGH_PASS / cell / 2)), out = new Float64Array(a.length);
  for (let y = 0; y < bins; y++) for (let x = 0; x < bins; x++) {
    let s = 0, c = 0;
    for (let yy = Math.max(0, y - r); yy <= Math.min(bins - 1, y + r); yy += 2) for (let xx = Math.max(0, x - r); xx <= Math.min(bins - 1, x + r); xx += 2) { s += a[yy * bins + xx]; c++; }
    out[y * bins + x] = a[y * bins + x] - s / c;
  }
  return out;
}
/** The value statistics of every bin of the fields pooled, and the autocorrelation lengths of their mean autocorrelation. */
function lineStatistics(fields, bins = STAT_BINS, cell = STAT_CELL, lengths = true) {
  const all = fields.flatMap(f => Array.from(f)), n = all.length, m = meanOf(all);
  let v2 = 0, v3 = 0;
  for (const v of all) { v2 += (v - m) ** 2; v3 += (v - m) ** 3; }
  const sd = Math.sqrt(v2 / n), sorted = all.sort((a, b) => a - b), top = Math.ceil(n * 0.1);
  let bright = 0;
  for (let i = n - top; i < n; i++) bright += sorted[i];
  const out = {mean: m, sd, skew: v3 / n / sd ** 3, top: bright / (m * n)};
  if (!lengths) return out;
  const mean = list => list[0].map((_, r) => meanOf(list.map(ac => ac[r])));
  out.efold = crossing(mean(fields.map(f => autocorrelation(f, bins, Math.floor(bins / 3)))), 1 / Math.E, cell);
  out.cell = crossing(mean(fields.map(f => autocorrelation(highPassed(f, bins, cell), bins, Math.floor(bins / 3)))), 0.1, cell);
  return out;
}
const referenceFields = new Map();
/** The photon count through all three layers over the patches (cached: the statistics and the mip check share it). */
function statReference(elevation, depth) {
  const key = `${elevation} ${depth}`;
  if (!referenceFields.has(key)) {
    const normalAt = pageSurface(statMap, statPhases, [1, 1]);
    referenceFields.set(key, STAT_PATCHES.map(([x0, y0], p) => photonCount({normalAt, sun: sunToward(elevation), depth, x0, y0, side: STAT_SIDE, bins: STAT_BINS, per: 4, seed: 7 + p})));
  }
  return referenceFields.get(key);
}
const patternCache = new Map();
const statPatterns = async elevation => {
  if (!patternCache.has(elevation)) patternCache.set(elevation, await causticPatterns(statMap.rgb, statMap.size, {sun: sunToward(elevation), lean: [1, 1]}));
  return patternCache.get(elevation);
};
/** A tier's gain over the patches, `cell` a bin (its footprint too). */
function modelFields(patterns, tier, elevation, depth, cell = STAT_CELL) {
  const bins = Math.round(STAT_SIDE / cell), sun = sunToward(elevation);
  return STAT_PATCHES.map(([x0, y0]) => Float64Array.from({length: bins * bins}, (_, k) => causticGain(patterns, {x: x0 + (k % bins + 0.5) * cell,
    y: y0 + (Math.floor(k / bins) + 0.5) * cell, depth, sun, lean: [1, 1], phases: statPhases, foot: cell, tier}).k));
}
const STAT_KEYS = ['sd', 'skew', 'top', 'efold', 'cell'];

test('the caustic tiers\' line statistics against the photon count through all three layers at 1, 2, 5 and 10 m under two suns', async t => {
  const lines = [];
  for (const elevation of STAT_SUNS) {
    const patterns = await statPatterns(elevation);
    for (const depth of STAT_DEPTHS) {
      const reference = lineStatistics(statReference(elevation, depth));
      lines.push(`sun ${elevation} deg, ${depth} m, reference: sd ${reference.sd.toFixed(3)} skew ${reference.skew.toFixed(2)} top ${reference.top.toFixed(3)} ` +
        `efold ${(100 * reference.efold).toFixed(1)} cm cell ${(100 * reference.cell).toFixed(1)} cm mean ${reference.mean.toFixed(3)}`);
      for (const tier of ['layers', 'fine', 'procedural']) {
        const s = lineStatistics(modelFields(patterns, tier, elevation, depth));
        const off = Object.fromEntries(STAT_KEYS.map(key => [key, s[key] / reference[key] - 1]));
        lines.push(`  ${tier}: ${STAT_KEYS.map(key => `${key} ${(100 * off[key]).toFixed(0)}%`).join(' ')} mean ${s.mean.toFixed(3)}`);
        // The full tier is judged on the look: every statistic within 25 % of the photon count's. (Six patches' mean follows the broad swell's focus,
        // up to a few per cent either way, the reference's too; the mean light over the waves' periods is the next test's.)
        if (tier === 'layers') for (const key of STAT_KEYS) assert.ok(Math.abs(off[key]) <= 0.25, `${tier}, ${key}: ${lines.at(-1)}`);
        // The cheaper tiers are look-alikes (the finest layer alone, or procedural lines): patterned and softer.
        else assert.ok(s.sd > 0.4 * reference.sd && s.skew > 0, `${tier}: ${lines.at(-1)}`);
      }
    }
  }
  t.diagnostic(lines.join('\n'));
});

test('the caustic tiers keep the bed\'s mean light: 1 within 0.02 over 512 m at every depth and both suns', async t => {
  const lines = [];
  for (const elevation of STAT_SUNS) {
    const patterns = await statPatterns(elevation), sun = sunToward(elevation);
    for (const tier of ['layers', 'fine', 'procedural']) {
      const means = [];
      for (const depth of [0.5, 1, 2, 5, 10, 20, 40]) {
        let seed = 99, sum = 0;
        const random = () => { seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0; return seed / 4294967296; };
        for (let q = 0; q < 40000; q++) sum += causticGain(patterns, {x: random() * 512 - 128, y: random() * 512 - 128, depth, sun, lean: [1, 1], phases: statPhases, foot: 0.02, tier}).k;
        means.push(sum / 40000);
      }
      lines.push(`sun ${elevation} deg, ${tier}: ${means.map(m => m.toFixed(4)).join(' ')}`);
      assert.ok(means.every(m => Math.abs(m - 1) <= 0.02), lines.at(-1));
    }
  }
  t.diagnostic(lines.join('\n'));
});

test('the caustic patterns\' mip levels: at 5 to 30 cm footprints no tier varies from pixel to pixel more than the photon count binned as coarse', async t => {
  const lines = [];
  for (const elevation of STAT_SUNS) {
    const patterns = await statPatterns(elevation);
    for (const depth of STAT_DEPTHS) {
      const row = [];
      for (const f of [2, 4, 6, 12]) {
        const bins = STAT_BINS / f, cell = STAT_CELL * f;
        const binned = statReference(elevation, depth).map(field => {
          const out = new Float64Array(bins * bins);
          for (let j = 0; j < STAT_BINS; j++) for (let i = 0; i < STAT_BINS; i++) out[Math.floor(j / f) * bins + Math.floor(i / f)] += field[j * STAT_BINS + i] / (f * f);
          return out;
        });
        const reference = lineStatistics(binned, bins, cell, false).sd;
        for (const tier of ['layers', 'fine', 'procedural']) {
          const sd = lineStatistics(modelFields(patterns, tier, elevation, depth, cell), bins, cell, false).sd;
          row.push(`${tier[0]} ${(100 * cell).toFixed(0)} cm ${sd.toFixed(3)}/${reference.toFixed(3)}`);
          assert.ok(sd <= reference, `sun ${elevation} deg, ${depth} m, ${tier} at ${cell} m: ${sd} against the photon count's ${reference}`);
        }
      }
      lines.push(`sun ${elevation} deg, ${depth} m: ${row.join(' | ')}`);
    }
  }
  t.diagnostic(lines.join('\n'));
});

test('the caustic patterns: tileable slices with mean 1, exact 1 under a flat map, a gain that fades with the water, needs a sun and blurs to 1 far away', async () => {
  const sun = sunToward(73.3), lean = [1, 1], phases = wavePhases(1021, 1001), patterns = await statPatterns(73.3);
  assert.equal(patterns.size, 256);
  assert.equal(patterns.levels, 9);
  assert.equal(patterns.layers.length, LAYERS.length);
  for (const layer of patterns.layers) {
    assert.equal(layer.brackets.length, CAUSTIC_BRACKETS);
    assert.ok(layer.focal > 0.5 && layer.focal < 100 && layer.code >= 1);
    for (const bracket of layer.brackets) {
      assert.equal(bracket.levels.length, 9);
      // A slice conserves the light: its mean is 1 at level 0 and at the last level (one texel), within the 16-bit code's rounding.
      for (const level of [0, 8]) {
        const data = bracket.levels[level], n = data.length / 4;
        for (const offset of [0, 2]) {
          let sum = 0;
          for (let q = 0; q < n; q++) sum += (data[4 * q + offset] * 256 + data[4 * q + offset + 1]) / layer.code;
          assert.ok(Math.abs(sum / n - 1) <= 1 / layer.code + 1e-9, `level ${level}: ${sum / n}`);
        }
      }
    }
  }
  // The finest layer focuses shallowest; the broad swell deepest.
  assert.ok(patterns.layers[FINEST].focal < patterns.layers[2].focal && patterns.layers[2].focal < patterns.layers[0].focal);
  // The read decodes the 16-bit pairs as the GPU filters the bytes: a level's one texel is that slice's mean.
  for (const [k0, k1] of [causticRead(patterns, 1, 2, 0.3, 0.7, 8)]) assert.ok(Math.abs(k0 - 1) < 0.01 && Math.abs(k1 - 1) < 0.01);
  // A flat map: no focal depth, every slice 1, the gain exactly 1 at every tier.
  const flat = new Uint8Array(64 * 64 * 3);
  for (let i = 0; i < 64 * 64; i++) flat.set([128, 128, 255], 3 * i);
  const none = await causticPatterns(flat, 64, {sun, lean});
  assert.ok(none.layers.every(l => l.focalInv === 0));
  for (const tier of ['layers', 'fine', 'procedural']) for (const depth of [0.3, 3, 30]) {
    assert.equal(causticGain(none, {x: 17.3, y: 40.1, depth, sun, lean, phases, foot: 0.01, tier}).k, 1, `${tier} ${depth}`);
  }
  assert.equal(await causticPatterns(flat, 48, {sun, lean}), null, 'not a power of two');
  assert.equal(await causticPatterns(flat, 64, {sun: [1, 0, 0], lean}), null, 'no sun');
  // The fade: the share of the sunlight reaching the bed unscattered, 0.98^(kd L_s). Clear water (kd 2) keeps two thirds at 10 m of path; murky water
  // (kd 40, Map Lab Fog) loses half within a metre and nine tenths within three.
  assert.ok(Math.abs(causticFade(2, 10) - 0.98 ** 20) < 1e-12 && causticFade(2, 10) > 0.66);
  assert.ok(causticFade(40, 1) < 0.45 && causticFade(40, 3) < 0.09 && causticFade(40, 0) === 1);
  assert.equal(causticFactor(3, 0.5, 1), 2);
  assert.equal(causticFactor(3, 1, 0), 1, 'a shadowed bed (no sun share) takes no caustic');
  assert.equal(causticFactor(0, 1, 1), 0, 'the darkest the clamp allows');
  for (const tier of ['layers', 'fine', 'procedural']) {
    // The level of detail: a pixel covering metres of bed averages the pattern to 1; near, the lines show.
    let worst = 0;
    for (let i = 0; i < 40; i++) worst = Math.max(worst, Math.abs(causticGain(patterns, {x: 30 + i * 3.7, y: 50 + i * 1.3, depth: 4, sun, lean, phases, foot: 20, tier}).k - 1));
    assert.ok(worst < 0.03, `${tier}: far away the gain is about 1: ${worst}`);
    const near = Array.from({length: 40}, (_, i) => causticGain(patterns, {x: 30 + i * 0.037, y: 50, depth: 2, sun, lean, phases, foot: 0.01, tier}).k);
    assert.ok(Math.max(...near) - Math.min(...near) > 0.5, `${tier}: near, the lines show`);
    // No depth, or no light body above the horizon: no gain.
    assert.equal(causticGain(patterns, {x: 10, y: 10, depth: 0, sun, lean, phases, foot: 0.02, tier}).k, 1);
    assert.equal(causticGain(patterns, {x: 10, y: 10, depth: 5, sun: [0.6, 0.8, 0], lean, phases, foot: 0.02, tier}).k, 1);
  }
  assert.equal(causticGain(patterns, {x: 10, y: 10, depth: 5, sun, lean, phases, foot: 0.02, tier: 'off'}).k, 1);
  assert.equal(causticGain(null, {x: 10, y: 10, depth: 5, sun, lean, phases, foot: 0.02, tier: 'layers'}).k, 1);
  // x_s: the sun's ray to the bed point left the surface up-sun of it, by depth tan θr; straight above under a vertical sun.
  const g = causticGain(patterns, {x: 100, y: 100, depth: 10, sun, lean, phases, foot: 0.02, tier: 'layers'});
  const tanR = Math.tan(Math.asin(Math.cos(73.3 * Math.PI / 180) / IOR));
  assert.ok(Math.abs(Math.hypot(g.at[0] - 100, g.at[1] - 100) - 10 * tanR) < 1e-9 && g.at[1] > 100);
  assert.deepEqual(causticGain(patterns, {x: 100, y: 100, depth: 10, sun: [0, 0, 1], lean, phases, foot: 0.02, tier: 'layers'}).at, [100, 100]);
  // The effective depth follows the look: half the lean is half the depth.
  const half = causticGain(patterns, {x: 100, y: 100, depth: 10, sun, lean: [0.5, 0.5], phases, foot: 0.02, tier: 'layers'});
  assert.ok(Math.abs(half.de - g.de / 2) < 1e-12 && Math.abs(g.de - 10) < 1e-9, 'the traced look itself: the depth as it is');
  // The finer layers' deflection blurs the coarser layers deeper down: a coarser level of detail at 20 m than at 1 m.
  const shallow = causticGain(patterns, {x: 100, y: 100, depth: 1, sun, lean, phases, foot: 0.001, tier: 'layers'});
  const deep = causticGain(patterns, {x: 100, y: 100, depth: 20, sun, lean, phases, foot: 0.001, tier: 'layers'});
  assert.ok(deep.lods[0] > shallow.lods[0] && deep.lods[2] > shallow.lods[2], JSON.stringify({shallow: shallow.lods, deep: deep.lods}));
  // The footprint's bias: a level finer at 2.5 cm and below, half a level from 5 cm.
  assert.deepEqual([0.01, 0.025, 0.05, 0.3].map(causticBias), [-1, -1, -0.5, -0.5]);
  assert.ok(causticBias(0.035) > -1 && causticBias(0.035) < -0.5);
});

// Resolve the CAUSTICS blocks of a shader's text (on: the #ifdef side, off: the #else side), leaving every other directive as it is.
function withCaustics(text, on) {
  const out = [], stack = [];
  for (const line of text.split('\n')) {
    const t = line.trim();
    if (t === '#ifdef CAUSTICS') { stack.push({caustic: true, keep: on}); continue; }
    if (/^#if/.test(t)) { stack.push({caustic: false}); out.push(line); continue; }
    const top = stack[stack.length - 1];
    if (t === '#else' && top?.caustic) { top.keep = !on; continue; }
    if (t === '#endif') { stack.pop(); if (top?.caustic) continue; out.push(line); continue; }
    if (stack.every(s => !s.caustic || s.keep)) out.push(line);
  }
  return out.join('\n');
}

// Resolve the CAUSTICS tier's conditionals (#if / #elif CAUSTICS <op> N, #else, #endif) of a text already resolved with CAUSTICS on, at define `code`.
function atTier(text, code) {
  const out = [], stack = [];
  const holds = condition => { const [, op, n] = condition.match(/CAUSTICS\s*(==|<|>)\s*(\d+)/); return op === '==' ? code === +n : op === '<' ? code < +n : code > +n; };
  for (const line of text.split('\n')) {
    const t = line.trim(), top = stack[stack.length - 1];
    if (/^#if\s+CAUSTICS\b/.test(t)) { const keep = holds(t); stack.push({tier: true, keep, taken: keep}); continue; }
    if (/^#if/.test(t)) { stack.push({tier: false}); out.push(line); continue; }
    if (/^#elif\s+CAUSTICS\b/.test(t) && top?.tier) { top.keep = !top.taken && holds(t); top.taken ||= top.keep; continue; }
    if (t === '#else' && top?.tier) { top.keep = !top.taken; top.taken = true; continue; }
    if (t === '#endif') { stack.pop(); if (top?.tier) continue; out.push(line); continue; }
    if (stack.every(s => !s.tier || s.keep)) out.push(line);
  }
  return out.join('\n');
}

test('the ocean\'s march finds a near floor from a far first guess: eight bisections where four lose it (ADR 0098)', () => {
  // The unbent ray passes the shelf's rim and meets the ground far on, so the march spans hundreds of metres; the bent ray meets the floor 10 m down.
  const eye = [0, 0, 25], view = [Math.sin(1.2), 0, -Math.cos(1.2)], distance = 25 / Math.cos(1.2), forward = view, floor = 10;
  const sceneAlong = dir => dir[2] < 0 ? (25 + floor) / -dir[2] * dir.reduce((s, c, k) => s + c * forward[k], 0) : Infinity;
  const input = {view, distance, forward, normal: [0, 0, 1], pane: false, sceneZ: 600, top: -25};
  const fine = refractedRay({...input, refine: water.OCEAN_REFINE}, sceneAlong);
  assert.equal(fine.reason, 'hit');
  assert.ok(Math.abs(fine.scene - floor / -fine.dir[2]) < 0.6, `met ${fine.scene} m along`);
  assert.equal(refractedRay(input, sceneAlong).reason, 'lost');
  assert.ok(fragmentShader('ocean').includes('marchWith(refrDepth, vEye, fragZ, tEye, rate, span, MARCH_STEPS, OCEAN_REFINE, hitAt, hitZ, cross, crossAt);'));
});

test('the caustic shaders keep the sampler count, read each property picture once at a bed hit and leave the shader without CAUSTICS as it was', () => {
  for (const kind of ['surface', 'pane', 'ocean', 'flat']) {
    const text = fragmentShader(kind), on = withCaustics(text, true), off = withCaustics(text, false);
    const samplers = t => [...t.matchAll(/uniform (sampler\w+) (\w+);/g)].map(m => m[2]).sort();
    assert.deepEqual(samplers(on), samplers(off), `${kind}: no sampler added (u_normal changes type only)`);
    assert.ok(on.includes('uniform sampler2DArray u_normal;') && off.includes('uniform sampler2D u_normal;') && !off.includes('sampler2DArray'), kind);
    const patternRead = `textureLod(u_normal, vec3(uv, float(${causticArrayLayer(0, 0)} + i * ${CAUSTIC_BRACKETS} + j)), lod)`;
    assert.ok(!/texture(Grad|Lod)?\(u_normal, (?!vec3\(uv, 0\.0\)|uv[,)])/.test(text.replace(patternRead, '')), `${kind}: the map is read through W_NORMAL and W_NORMAL_GRAD only`);
    assert.ok(!off.includes('w_causticGain') && !off.includes('causticHit') && !off.includes('through *= caustic'), `${kind}: off, no caustic code`);
  }
  for (const kind of ['surface', 'pane']) {
    const on = withCaustics(fragmentShader(kind), true);
    assert.ok(on.includes('float w_causticGain(vec2 bed, float depth, vec3 sun, vec2 lean, float foot, out float sunPath)'), 'the gain behind one function: bed point and depth in, k out');
    assert.equal(on.split('float bedDepth = bedDepthAt(bedXY), sunPath;').length - 1, 1, 'one fetch of the depth at a bed hit');
    assert.equal(on.split('dot(textureLod(u_shareTex, bedUv(bedXY), 0.0), u_sunMask)').length - 1, 1, 'and one of the shares, the sun share by its mask');
    assert.ok(on.includes('bool causticHit = shows == SHOW_SAMPLE && fromBed;') && on.includes('causticFade = pow(0.98, max(w_water(bedLook, 0).a, 0.0) * sunPath);')
      && on.includes('float caustic = 1.0 + (causticKp - 1.0) * sunShare * bedShare;') && on.includes('through *= caustic;'), 'the fade and the sun share outside the gain, on the bed\'s light');
    assert.ok(on.includes('if (u_mode > 5.5) { fragColor = vec4(causticKp / 4.0, sunShare, causticFade, 1.0); return; }'), 'the caustic diagnostic');
    const main = on.slice(on.indexOf('void main()'));
    assert.ok(main.indexOf('u_mode > 5.5') < main.indexOf('u_mode > 4.5'), 'the diagnostic before the other modes');
    assert.ok(on.includes('fragColor.a = causticHit ? 253.0 / 255.0 : 254.0 / 255.0;'), 'B\'s alpha marks the bed hits');
    assert.ok(on.includes(`uniform vec3 u_causticBlend[${3 * CAUSTIC_BRACKETS}];`) && on.includes('uniform vec2 u_causticTrace;'), 'the patterns\' uniforms');
    // The caustic tiers: every layer's pattern (one read a layer, its bracket's two slices in one texel), the finest layer's alone, or no read at all.
    const patternRead = `textureLod(u_normal, vec3(uv, float(${causticArrayLayer(0, 0)} + i * ${CAUSTIC_BRACKETS} + j)), lod)`;
    const layers = atTier(on, CAUSTIC_CODES.layers), fine = atTier(on, CAUSTIC_CODES.fine), procedural = atTier(on, CAUSTIC_CODES.procedural);
    assert.equal(layers.split(patternRead).length - 1, 1, 'one pattern fetch, in the layer\'s function');
    assert.equal(layers.split('k *= w_causticLayer(').length - 1, LAYERS.length, 'the product of every layer');
    assert.ok(fine.includes(`return w_causticLayer(${FINEST}, uv${FINEST},`) && !fine.includes('k *= w_causticLayer('), 'the finest layer alone');
    assert.ok(!procedural.includes(patternRead) && !procedural.includes('w_causticLayer') && procedural.includes('w_procedural(uv0'), 'the procedural lines: no read');
    assert.ok(layers.includes(`const float W_SLICES[${CAUSTIC_SLICES.length}]`) && !procedural.includes('W_SLICES'), 'the slices only where a pattern is read');
    for (const tiered of [layers, fine, procedural]) assert.ok(!/#(el)?if\s+CAUSTICS/.test(tiered), 'every tier conditional resolved');
  }
  // The ocean draws them on the ground and the shelf it shows beside a region at its level (ADR 0098), and reads no property picture. The flat ocean is bottomless:
  // with CAUSTICS it only reads its waves through the array, and names nothing of the caustics' own (a stray name would not compile, as the browser found once).
  const ocean = withCaustics(fragmentShader('ocean'), true);
  assert.ok(ocean.includes('float gain = w_causticGain(x.xy, top - x.z,') && ocean.includes('float through = transmittance * (1.0 - k) * caustic;') && !ocean.includes('u_propTex'));
  const flat = withCaustics(fragmentShader('flat'), true).split('\n').filter(line => !/^uniform /.test(line.trim())).join('\n');
  assert.ok(!/caustic/i.test(flat.replace(/\/\/.*$/gm, '')), 'flat: bottomless, no caustics');
});
