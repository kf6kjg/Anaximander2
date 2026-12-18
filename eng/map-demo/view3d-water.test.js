import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {decodeLook, decodeWater, parseLookFile} from './view3d-aerial.js';
import {BED_MAX_PATH, BED_REFINE, BED_STEPS, EDGE_FADE, EXIT_FADE, FAR_RIPPLE, IOR, LAYERS, MARCH_REACH, MARCH_STEPS, MARCH_THICKNESS, MARCH_THICKNESS_SHARE, MAX_PATH, MENISCUS, MENISCUS_WIDTH, MIN_FORWARD,
  OCEAN_DEPTH, PANE_GLINT, PANE_REFLECT_CAP, PANE_STEP, PLANE_TOLERANCE, PLANE_TOLERANCE_SHARE, REFINE_STEPS, REFRACT_SLOPE, REFRACTION_ON, STRUCTURE_LIFT, STRUCTURE_REFINE, STRUCTURE_STEPS, WALK_COLUMNS, bedLimit, bedRay,
  GLINT_LEVELS, GLINT_SLOPE, depthOf, edgeFade, exitShare, flatten, followWater, fresnel, glintAlpha, glintGain, glintVariance, glitter, keptWavef, punctual, layerLod, leaveWater, lostAt, lostVariance, meniscusWeight, oceanSeen, refract, refractedRay, refractionNormal, shade, shadeOcean, shadeOverScene,
  FIELD_CELLS, FIELD_COARSE, FIELD_NORMAL_REACH, SIDE_AMBIENT, structureFirst, surfaceNormal, traceBed, waterPath, waterTable, wavePhases} from './view3d-water.js';
import {VERTEX_SHADER, fragmentShader} from './view3d-water-glsl.js';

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
    assert.ok(text.includes('traceField(p, t, top, bKind == B_HIT ? bS : fKind == B_HIT ? fS : limit, sS, sT, sN) == F_HIT')
      && text.includes('traceField(e, b, top, b2 == B_HIT ? b2S : bedLimit(e, b, top), s2, t2, n2) == F_HIT') && text.includes('behind = fieldColour(fieldAt, fieldN, fieldQ);')
      && new RegExp(`const int FIELD_COARSE = ${FIELD_COARSE};`).test(text) && new RegExp(`const int FIELD_CELLS = ${FIELD_CELLS};`).test(text)
      && new RegExp(`const float SIDE_AMBIENT = ${SIDE_AMBIENT};`).test(text) && new RegExp(`const int FIELD_NORMAL_REACH = ${FIELD_NORMAL_REACH};`).test(text), 'the structure field in the bent and the totally reflected ray');
    for (const name of ['u_fieldTop', 'u_fieldBottom', 'u_fieldCoarse', 'u_field', 'u_fieldFar', 'u_fieldLo', 'u_fieldHi']) assert.match(text, new RegExp(`uniform [A-Za-z0-9]+ ${name};`), name);
    assert.ok(new RegExp(`const float EDGE_FADE = ${EDGE_FADE};`).test(text));
    // The march and its bisections: MARCH_STEPS and REFINE_STEPS alone, STRUCTURE_STEPS and STRUCTURE_REFINE beside the bed trace.
    assert.ok(/for \(int k = 1; k <= steps; k\+\+\)/.test(text) && /for \(int j = 0; j < refine; j\+\+\)/.test(text)
      && text.includes('marchWith(depth, origin, originZ, dir, rate, span, MARCH_STEPS, REFINE_STEPS,'), 'the march and its bisections');
    assert.ok(text.includes('e.z + planeTolerance(') && text.includes('1.0 - IOR * IOR * (1.0 - c2 * c2)') && text.includes('oceanSeen(voidLook, shownDir, shownAt)'),
      'the above-plane rule, the second bend and the ocean beyond a face');
    // The march reads the depth at level 0 (its reads sit in loops and branches).
    assert.ok(text.includes('textureLod(depth, s, 0.0)') && !/texture\((sceneDepth|refrDepth|depth), (su|suv|mu)\)/.test(text), 'explicit-level depth reads');
    for (const name of ['sceneColor', 'sceneDepth', 'u_lookTex', 'u_waterTex', 'u_regionTex', 'u_cellTex', 'u_skyTex', 'u_normal', 'u_propTex', 'u_nearFar',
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
    assert.ok(/for \(int k = 1; k <= BED_STEPS; k\+\+\)/.test(text) && /for \(int j = 0; j < BED_REFINE; j\+\+\)/.test(text), 'the bed trace and its bisections');
    assert.ok(text.includes('return top - DEPTH_RANGE * c * c;') && text.includes('textureLod(u_propTex, bedUv(xy), 0.0).r'), 'the bed from the depth code');
    assert.match(text, new RegExp(`const float EXIT_FADE = ${EXIT_FADE}\\.0;`));
    assert.ok(text.includes('int bKind = traceBed(p, t, top, limit, true, bS, bQ);') && text.includes('traceBed(e, b, top, bedLimit(e, b, top), true, b2S, b2Q)'), 'both rays traced');
    // The edge fade: the bed read on past the tile's edge, mixed with the unbent ray's pixel by its share (after the field's trace).
    assert.ok(text.includes('traceBed(p, t, top, limit, false, fS, fQ)') && text.includes('exitShare(fQ)')
      && text.includes('behind = mix(behind, bedSeen, bedShare);'), 'the edge fade');
    assert.ok(!text.includes('structureFirst(') && text.includes('textureGrad(u_bedTex, bedUv(bedXY)'), 'the field replaces the nearer-structure rule; the drape');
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
    const bed = {x0: c.bed.x0, y0: c.bed.y0, size: c.bed.size, heightAt: (x, y) => c.bed.boxes.reduce((h, b) => x >= b.x0 && x <= b.x1 && y >= b.y0 && y <= b.y1 ? Math.max(h, b.height) : h, c.bed.base)};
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
