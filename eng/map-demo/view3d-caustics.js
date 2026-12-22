// Bed caustics as photon-traced line networks (ADR 0087; it retires the earlier linear divergence model). The waves focus the sun's light on
// the bed into thin bright lines; the page draws them as a gain k with mean 1 on the bed's baked sun share (`causticFactor` of view3d-water.js).
//
// Each of the page's three wave layers is periodic on its own, so its caustic is too: at load the sun is traced through each layer alone (exact
// Snell, the look's sun, the layer's lean and weight, the other layers flat) down to a flat bed at a few depth slices about the layer's focal depth,
// and the photons are splatted into one tileable image per layer and slice over that layer's period, blurred by the refracted sun disc and
// mip-mapped. Nothing is shipped: the images are derived on the page from the code-made normal map's bytes. At a bed point the shader reads each layer
// where the sun's ray to it crossed the surface (x_s, through the same warp the surface uses), blends the two slices about the point's depth and
// multiplies the layers. Two corrections, both measured against the photon count through all three layers (the reference, view3d-water.test.js):
// - a finer layer deflects the light that a coarser one focuses, which blurs the coarser layer's lines by its slope's spread over the depth
//   (CAUSTIC_SPREAD: the coarser layer is read no finer than that spread);
// - past a coarser layer's focus, several sheets of the surface reach one bed point, each with its own fine network, which washes the finer
//   layers' contrast out (CAUSTIC_WASH).
// Mip-mapping is the level of detail: a line stays while it spans a pixel or two and then averages to 1 (review finding S2's grain).
//
// The tiers follow the mirror ladder (view3d-reflect.js): `layers` (all three; `best` and `full`), `fine` (the finest layer alone; `reduced`) and
// `procedural` (no texture read: one octave of three-cosine ridge lines per layer in its own coordinates, summed, mean 1; `off`).
import {IOR, LAYERS, WARP} from './view3d-water.js';

/** The sun's angular radius in the air (the photon reference's disc): the patterns are blurred by its refracted footprint on the bed. */
export const CAUSTIC_SUN = 0.25 * Math.PI / 180;
/** The depth slices of each layer's pattern, in multiples of the layer's focal depth (`causticFocal`). */
export const CAUSTIC_SLICES = [0.2, 0.5, 1.2, 3, 7];
/** Neighbouring slices share an array layer (red and green the shallower slice's gain in 16 bits, blue and alpha the deeper's): one read per layer. */
export const CAUSTIC_BRACKETS = CAUSTIC_SLICES.length - 1;
/** Photons per texel side in the trace (a regular grid, splatted bilinearly). */
export const CAUSTIC_PER = 2;
/** The finer layers' deflection blur on a coarser layer: it is read no finer than this many times their slope's spread over the depth. */
export const CAUSTIC_SPREAD = 3;
/** The coarser layers' wash on a finer one: its contrast is divided by sqrt(1 + CAUSTIC_WASH sum (depth / coarser focal depth)^2). */
export const CAUSTIC_WASH = 0.2;
/** The level-of-detail bias, from the first footprint (m) to the second: a level finer than the footprint's at a few centimetres (the trilinear
 * read is wider than a pixel's box), half a level finer from 5 cm (where a coarser read keeps the variance under the photon count's). */
export const CAUSTIC_BIAS = [-1, -0.5], CAUSTIC_BIAS_FEET = [0.025, 0.05];
/** The wave layers' weights in wavef (view3d-water-glsl.js w_wave sums). */
export const WAVE_WEIGHTS = [0.5, 0.2, 0.3];
/** The array layer of wave layer `i`'s bracket `j` (layer 0 is the normal map itself). */
export const causticArrayLayer = (i, j) => 1 + i * CAUSTIC_BRACKETS + j;
/** The texture array's layers: the normal map and every layer's brackets. */
export const CAUSTIC_ARRAY_LAYERS = causticArrayLayer(LAYERS.length, 0);
/** The tiers, cheapest first ('off' draws none), and their CAUSTICS define. */
export const CAUSTIC_TIERS = ['off', 'procedural', 'fine', 'layers'];
export const CAUSTIC_CODES = {layers: 1, fine: 2, procedural: 3};

const area = i => 1 / (LAYERS[i][0] * LAYERS[i][1]);
/** The finest wave layer (the smallest period), and for each layer the layers finer than it. */
export const FINEST = LAYERS.reduce((best, _, i) => (area(i) < area(best) ? i : best), 0);
export const FINER = LAYERS.map((_, i) => LAYERS.map((__, j) => j).filter(j => area(j) < area(i)));
/** The wave layers each tier draws. */
export const TIER_LAYERS = {layers: LAYERS.map((_, i) => i), fine: [FINEST], procedural: []};

/** The tier the mirror ladder's tier asks for: `best` and `full` all layers, `reduced` the finest, `off` the procedural lines. */
export const ladderCaustics = tier => (tier === 'best' || tier === 'full' ? 'layers' : tier === 'reduced' ? 'fine' : 'procedural');

/**
 * The refraction of the sun at the flat surface: cos θr and the slope-to-landing derivative's two terms (ADR 0087: G = g0 I + g1 l_xy l_xy^T),
 * with gMax its larger eigenvalue (the lean's and the depth's scale between looks) and g the eigenvalues' geometric mean (a layer's focal depth).
 */
export function sunGeometry(sun) {
  const eta = 1 / IOR, ci = sun[2], si2 = Math.max(1 - ci * ci, 0), cr = Math.sqrt(1 - eta * eta * si2);
  const g0 = (cr - eta * ci) / cr, g1 = eta * (eta - eta * eta * ci / cr) / (cr * cr);
  return {cr, g0, g1, gMax: Math.max(Math.abs(g0), Math.abs(g0 + g1 * si2)), g: Math.sqrt(Math.abs(g0 * (g0 + g1 * si2)))};
}

/** The code-made map decoded as the page decodes it (c / 255 x 2 - 1, rows from the image's top), its mean z, its slope's and its derivative's rms. */
export function mapStatistics(rgb, size) {
  const n = size * size, decoded = new Float64Array(3 * n);
  let z = 0, s2 = 0;
  for (let i = 0; i < 3 * n; i++) decoded[i] = rgb[i] / 255 * 2 - 1;
  for (let i = 0; i < n; i++) { z += decoded[3 * i + 2]; s2 += decoded[3 * i] ** 2 + decoded[3 * i + 1] ** 2; }
  const at = (c, r, k) => decoded[((((r % size) + size) % size) * size + (((c % size) + size) % size)) * 3 + k];
  let d2 = 0;
  for (let r = 0; r < size; r++) for (let c = 0; c < size; c++) {
    d2 += ((at(c + 1, r, 0) - at(c - 1, r, 0)) / 2 * size) ** 2 + ((at(c, r - 1, 1) - at(c, r + 1, 1)) / 2 * size) ** 2;
  }
  return {size, decoded, z: z / n, slope: Math.sqrt(s2 / (2 * n)), derivative: Math.sqrt(d2 / (2 * n))};
}

/** Wave layer `i`'s rms focal depth under `sun` with the look's `lean` (m): z / (g leanMax w |T| / sqrt 2 rms(dn)); Infinity for a flat map. */
export function causticFocal(stats, i, sun, lean) {
  const rate = sunGeometry(sun).g * Math.max(Math.abs(lean[0]), Math.abs(lean[1])) * WAVE_WEIGHTS[i] * Math.hypot(...LAYERS[i]) / Math.SQRT2 * stats.derivative / stats.z;
  return rate > 0 ? 1 / rate : Infinity;
}

/**
 * One wave layer's photon pattern at `depth` (m): the irradiance on a flat bed relative to flat water, `size` x `size` texels over the layer's period
 * (texel (c, j) at texture coordinate ((c + 0.5) / size, (j + 0.5) / size), rows from v = 0 up), indexed by where the flat surface's ray to the bed point
 * crossed the surface. Photons start on a regular grid (CAUSTIC_PER a texel side) over one period, are bent at the layer's leaned normal (the other
 * layers flat at the map's mean z) by Snell's law, land `depth` down and are splatted bilinearly with wrap (so the mean is exactly 1); the result is
 * blurred by the refracted sun disc's footprint (a Gaussian of half its radius).
 */
export function traceLayer(stats, i, sun, lean, depth) {
  const steps = layerSteps(stats, i, sun, lean, depth);
  for (;;) { const step = steps.next(); if (step.done) return step.value; }
}
/** The rows of photons, or of the blur, between two chances to pause. */
const STEP_ROWS = 16;
/** traceLayer in steps: a generator that yields every STEP_ROWS rows and returns the image. */
function* layerSteps(stats, i, sun, lean, depth) {
  const {size, decoded, z} = stats, [sx, sy] = LAYERS[i], w = WAVE_WEIGHTS[i], eta = 1 / IOR, {cr} = sunGeometry(sun);
  const fx = eta * sun[0] * depth / cr, fy = eta * sun[1] * depth / cr, image = new Float64Array(size * size), m = size * CAUSTIC_PER;
  const weight = 1 / (CAUSTIC_PER * CAUSTIC_PER), [l0, l1, l2] = sun;
  for (let j = 0; j < m; j++) {
    if (j % STEP_ROWS === 0) yield;
    const v = (j + 0.5) / m, y = (1 - v) * size - 0.5, y0 = Math.floor(y), ty = y - y0;
    const r0 = ((y0 % size) + size) % size, r1 = (r0 + 1) % size;
    for (let c = 0; c < m; c++) {
      const u = (c + 0.5) / m, x = u * size - 0.5, x0 = Math.floor(x), tx = x - x0;
      const c0 = ((x0 % size) + size) % size, c1 = (c0 + 1) % size;
      const A = (r0 * size + c0) * 3, B = (r0 * size + c1) * 3, C = (r1 * size + c0) * 3, D = (r1 * size + c1) * 3;
      const nx0 = decoded[A] + (decoded[B] - decoded[A]) * tx, nx1 = decoded[C] + (decoded[D] - decoded[C]) * tx;
      const ny0 = decoded[A + 1] + (decoded[B + 1] - decoded[A + 1]) * tx, ny1 = decoded[C + 1] + (decoded[D + 1] - decoded[C + 1]) * tx;
      const nz0 = decoded[A + 2] + (decoded[B + 2] - decoded[A + 2]) * tx, nz1 = decoded[C + 2] + (decoded[D + 2] - decoded[C + 2]) * tx;
      let n0 = lean[0] * w * (nx0 + (nx1 - nx0) * ty), n1 = lean[1] * w * (ny0 + (ny1 - ny0) * ty), n2 = w * (nz0 + (nz1 - nz0) * ty) + (1 - w) * z;
      const nl = Math.hypot(n0, n1, n2);
      n0 /= nl; n1 /= nl; n2 /= nl;
      const cosine = l0 * n0 + l1 * n1 + l2 * n2, k = 1 - eta * eta * (1 - cosine * cosine);
      if (k < 0) continue;
      const b = eta * cosine - Math.sqrt(k), t0 = -eta * l0 + b * n0, t1 = -eta * l1 + b * n1, t2 = -eta * l2 + b * n2;
      if (!(t2 < 0)) continue;
      const pu = (u / sx + t0 * depth / -t2 + fx) * sx * size - 0.5, pv = (v / sy + t1 * depth / -t2 + fy) * sy * size - 0.5;
      const iu = Math.floor(pu), iv = Math.floor(pv), au = pu - iu, av = pv - iv;
      const a0 = ((iu % size) + size) % size, a1 = (a0 + 1) % size, b0 = ((iv % size) + size) % size, b1 = (b0 + 1) % size;
      image[b0 * size + a0] += weight * (1 - au) * (1 - av); image[b0 * size + a1] += weight * au * (1 - av);
      image[b1 * size + a0] += weight * (1 - au) * av; image[b1 * size + a1] += weight * au * av;
    }
  }
  const sigma = depth * Math.tan(CAUSTIC_SUN) / IOR / (cr * cr) / 2;
  yield* blurWrapped(image, size, sigma * sx * size, sigma * sy * size);
  return image;
}

/** A separable Gaussian blur with wrap, `su` and `sv` its standard deviations in texels along u and v (none under a third of a texel). */
function* blurWrapped(image, size, su, sv) {
  for (const [sigma, along] of [[su, true], [sv, false]]) {
    if (!(sigma > 0.3)) continue;
    const r = Math.ceil(3 * sigma), kernel = [];
    let total = 0;
    for (let t = -r; t <= r; t++) { const v = Math.exp(-t * t / (2 * sigma * sigma)); kernel.push(v); total += v; }
    const out = new Float64Array(size * size);
    for (let j = 0; j < size; j++) {
      if (j % STEP_ROWS === 0) yield;
      for (let c = 0; c < size; c++) {
        let sum = 0;
        for (let t = -r; t <= r; t++) {
          const cc = along ? (((c + t) % size) + size) % size : c, jj = along ? j : (((j + t) % size) + size) % size;
          sum += kernel[t + r] * image[jj * size + cc];
        }
        out[j * size + c] = sum / total;
      }
    }
    image.set(out);
  }
}

/** Box-filtered mip levels of a square image, level 0 first (exact means: no rounding until encoding). */
function mipLevels(image, size) {
  const levels = [image];
  for (let s = size >> 1; s >= 1; s >>= 1) {
    const p = levels.at(-1), q = s * 2, out = new Float64Array(s * s);
    for (let j = 0; j < s; j++) for (let c = 0; c < s; c++) {
      out[j * s + c] = (p[2 * j * q + 2 * c] + p[2 * j * q + 2 * c + 1] + p[(2 * j + 1) * q + 2 * c] + p[(2 * j + 1) * q + 2 * c + 1]) / 4;
    }
    levels.push(out);
  }
  return levels;
}

const variance = a => { let s = 0; for (const v of a) s += (v - 1) * (v - 1); return s / a.length; };
const covariance = (a, b) => { let s = 0; for (let q = 0; q < a.length; q++) s += (a[q] - 1) * (b[q] - 1); return s / a.length; };

/**
 * The caustic patterns of the code-made normal map (`rgb` as normalPixels reads it, `size` a power of two) for one look (`sun` the unit air direction
 * to the sun, `lean` the look's lean): per wave layer its focal depth's inverse, the code of a gain of 1 (a slice's gain is its 16-bit code / `code`),
 * its brackets (each `levels`, RGBA bytes per mip level, rows from v = 0 up, and `blend`, the two slices' variances and covariance about 1) and the
 * slope's rms (the deflection blur). Null where the size is not a power of two or the bytes are short. `pause` is called every few milliseconds of work and
 * what it returns is awaited, so a page that has no worker for this can draw between.
 */
export async function causticPatterns(rgb, size, {sun, lean}, pause = null) {
  if (!(size >= 1) || !Number.isInteger(Math.log2(size)) || !rgb || rgb.length < size * size * 3 || !(sun?.[2] > 0.01)) return null;
  const stats = mapStatistics(rgb, size), {gMax} = sunGeometry(sun), leanMax = Math.max(Math.abs(lean[0]), Math.abs(lean[1]));
  const layers = [];
  for (let i = 0; i < LAYERS.length; i++) {
    const focal = causticFocal(stats, i, sun, lean), flat = !Number.isFinite(focal);
    const slices = [];
    for (const m of CAUSTIC_SLICES) {
      let image = new Float64Array(size * size).fill(1);
      if (!flat) {
        const steps = layerSteps(stats, i, sun, lean, m * focal);
        for (;;) {
          const step = steps.next();
          if (step.done) { image = step.value; break; }
          if (pause) await pause();
        }
      }
      slices.push(mipLevels(image, size));
      if (pause) await pause();
    }
    let peak = 1;
    for (const s of slices) for (const v of s[0]) peak = Math.max(peak, v);
    const code = Math.max(1, Math.floor(65535 / peak));
    const encoded = [];
    for (const s of slices) {
      encoded.push(s.map(level => Uint16Array.from(level, v => Math.min(Math.max(Math.round(v * code), 0), 65535))));
      if (pause) await pause();
    }
    const brackets = [];
    for (let j = 0; j < CAUSTIC_BRACKETS; j++) {
      const levels = encoded[j].map((lower, L) => {
        const upper = encoded[j + 1][L], bytes = new Uint8Array(lower.length * 4);
        for (let q = 0; q < lower.length; q++) {
          bytes[4 * q] = lower[q] >> 8; bytes[4 * q + 1] = lower[q] & 255; bytes[4 * q + 2] = upper[q] >> 8; bytes[4 * q + 3] = upper[q] & 255;
        }
        return bytes;
      });
      brackets.push({levels, blend: [variance(slices[j][0]), variance(slices[j + 1][0]), covariance(slices[j][0], slices[j + 1][0])]});
      if (pause) await pause();
    }
    layers.push({focal, focalInv: flat ? 0 : 1 / focal, code, brackets, slope: WAVE_WEIGHTS[i] * stats.slope / stats.z * leanMax});
  }
  return {size, levels: Math.log2(size) + 1, sun: [...sun], lean: [...lean], trace: gMax * leanMax, layers};
}

/**
 * The bytes of the caustic texture array's level 0 (RGBA, CAUSTIC_ARRAY_LAYERS layers of `size` x `size`): layer 0 the normal map (`rgb` as normalPixels reads
 * it, put in GL's row order as the page's 2D texture holds it), then every pattern's brackets; with `patterns` null the normal map alone, one layer.
 */
export function causticArrayBytes(rgb, size, patterns) {
  const texels = size * size, data = new Uint8Array(texels * 4 * (patterns ? CAUSTIC_ARRAY_LAYERS : 1));
  for (let j = 0; j < size; j++) for (let c = 0; c < size; c++) {
    const o = 4 * (j * size + c), i = 3 * ((size - 1 - j) * size + c);
    data[o] = rgb[i]; data[o + 1] = rgb[i + 1]; data[o + 2] = rgb[i + 2]; data[o + 3] = 255;
  }
  patterns?.layers.forEach((layer, i) => layer.brackets.forEach((bracket, j) => data.set(bracket.levels[0], texels * 4 * causticArrayLayer(i, j))));
  return data;
}

/**
 * The uniforms a tier reads (the shader's u_caustic*): per wave layer the code of 1, its focal depth's inverse, its deflection blur per metre of
 * effective depth (CAUSTIC_SPREAD times the finer drawn layers' slope spread, gMax at the traced look) and its wash (CAUSTIC_WASH times the coarser
 * drawn layers' focal inverses squared); every bracket's blend; the traced look's gMax leanMax and the patterns' size.
 */
export function causticUniforms(patterns, tier) {
  const used = TIER_LAYERS[tier] ?? [], {gMax} = sunGeometry(patterns.sun), layers = patterns.layers;
  return {
    code: layers.map(l => l.code),
    focal: layers.map(l => l.focalInv),
    spread: layers.map((_, i) => CAUSTIC_SPREAD * gMax * Math.hypot(0, ...FINER[i].filter(j => used.includes(j)).map(j => layers[j].slope))),
    wash: layers.map((_, i) => CAUSTIC_WASH * used.filter(j => FINER[j].includes(i)).reduce((s, j) => s + layers[j].focalInv ** 2, 0)),
    blend: layers.flatMap(l => l.brackets.map(b => b.blend)),
    trace: patterns.trace,
    size: patterns.size,
  };
}

const UNIFORMS = new WeakMap();

/** One bracket of a layer read at (u, v) and level `lod`, trilinear with repeat, as the GPU filters the bytes: [the shallower slice's gain, the deeper's]. */
export function causticRead(patterns, i, j, u, v, lod) {
  const bracket = patterns.layers[i].brackets[j], top = bracket.levels.length - 1, x = Math.min(Math.max(Number.isNaN(lod) ? 0 : lod, 0), top);
  const k = Math.min(Math.floor(x), Math.max(top - 1, 0)), f = top === 0 ? 0 : x - k;
  const bilinear = L => {
    const s = patterns.size >> L, data = bracket.levels[L];
    const px = u * s - 0.5, py = v * s - 0.5, x0 = Math.floor(px), y0 = Math.floor(py), fx = px - x0, fy = py - y0;
    const i0 = ((x0 % s) + s) % s, i1 = (i0 + 1) % s, j0 = ((y0 % s) + s) % s, j1 = (j0 + 1) % s;
    return [0, 1, 2, 3].map(q => {
      const a = data[(j0 * s + i0) * 4 + q], b = data[(j0 * s + i1) * 4 + q], c = data[(j1 * s + i0) * 4 + q], d = data[(j1 * s + i1) * 4 + q];
      const lower = a + (b - a) * fx;
      return (lower + (c + (d - c) * fx - lower) * fy) / 255;
    });
  };
  let c = bilinear(k);
  if (f > 0) { const d = bilinear(k + 1); c = c.map((value, q) => value + (d[q] - value) * f); }
  const code = patterns.layers[i].code;
  return [(c[0] * 65280 + c[1] * 255) / code, (c[2] * 65280 + c[3] * 255) / code];
}

/** The level-of-detail bias at a footprint `foot` (m): CAUSTIC_BIAS's first value to its second, linear in the footprint's log between CAUSTIC_BIAS_FEET. */
export function causticBias(foot) {
  const t = Math.min(Math.max(Math.log2(Math.max(foot, 1e-6) / CAUSTIC_BIAS_FEET[0]) / Math.log2(CAUSTIC_BIAS_FEET[1] / CAUSTIC_BIAS_FEET[0]), 0), 1);
  return CAUSTIC_BIAS[0] + (CAUSTIC_BIAS[1] - CAUSTIC_BIAS[0]) * t;
}

/** Wave layer i's gain at the effective depth `de`, read at (u, v) with the texture rate `rate` (texels a metre) and the footprint `foot`. */
function layerGain(patterns, uniforms, i, u, v, rate, de, foot) {
  const s = de * uniforms.focal[i], last = CAUSTIC_SLICES.length - 1;
  let j = 0;
  while (j < CAUSTIC_BRACKETS - 1 && s > CAUSTIC_SLICES[j + 1]) j++;
  const lod = Math.max(Math.log2(Math.max(foot * rate, 1e-9)) + causticBias(foot), Math.log2(Math.max(de * uniforms.spread[i] * rate, 1e-9)));
  const [k0, k1] = causticRead(patterns, i, j, u, v, lod);
  let k;
  if (s <= CAUSTIC_SLICES[0]) k = 1 + (k0 - 1) * s / CAUSTIC_SLICES[0];
  else if (s >= CAUSTIC_SLICES[last]) k = k1;
  else {
    const t = (s - CAUSTIC_SLICES[j]) / (CAUSTIC_SLICES[j + 1] - CAUSTIC_SLICES[j]), [va, vb, cab] = uniforms.blend[i * CAUSTIC_BRACKETS + j];
    const blended = (1 - t) * (1 - t) * va + t * t * vb + 2 * t * (1 - t) * cab, target = (1 - t) * va + t * vb;
    k = k0 + (k1 - k0) * t;
    if (blended > 0) k = 1 + (k - 1) * Math.sqrt(target / blended);
  }
  return {k: Math.max(1 + (k - 1) / Math.sqrt(1 + de * de * uniforms.wash[i]), 0), lod};
}

// The procedural tier: one octave of three-cosine ridges per wave layer, in that layer's texture coordinates (integer wave vectors, so each is
// periodic over its layer's period), bright along the level set through the sum's saddles (a connected network of thin lines). Each octave's
// contrast follows its layer as the patterns do: it grows with the depth to its focal depth, is washed by the coarser layers past their focus and
// fades where the footprint or the finer layers' deflection spread covers its lines. Each octave has mean 1 over its period, and their deviations are
// summed (a product of the octaves drifted 1 to 2 % from 1: the layers' scales are rational multiples, so the octaves' harmonics meet).
/** The octave: two integer wave vectors (the third closes the triangle), the ridge's width in the sum, its contrast at full depth, and the width (in
 * its shortest wavelengths) at which a footprint or a blur halves it. */
export const PROCEDURAL = {a: [7, 2], b: [-3, 4], width: 0.15, gain: 2.2, fade: 0.25};
/** An octave's contrast reaches full strength at this share of its layer's focal depth. */
export const PROCEDURAL_RAMP = 0.5;
/**
 * The ridge (0..1) at texture coordinate (u, v). It is not filtered by the footprint, only faded with it (`proceduralGain`): a line narrower than a
 * pixel is point-sampled at the faded contrast until the fade takes it (a band-limited ridge, a Gaussian in the sum widened by the footprint,
 * was tried and lost the network's fine scale and the mean at depth).
 */
export function proceduralRidge(u, v) {
  const p = 2 * Math.PI, a = p * (PROCEDURAL.a[0] * u + PROCEDURAL.a[1] * v), b = p * (PROCEDURAL.b[0] * u + PROCEDURAL.b[1] * v);
  const q = (Math.cos(a) + Math.cos(b) + Math.cos(a + b) + 1) / PROCEDURAL.width;
  return Math.exp(-q * q);
}
/** The ridge's mean over its period (a 512 x 512 grid; the function is smooth and periodic). */
export const PROCEDURAL_MEAN = (() => {
  const n = 512;
  let sum = 0;
  for (let j = 0; j < n; j++) for (let c = 0; c < n; c++) sum += proceduralRidge((c + 0.5) / n, (j + 0.5) / n);
  return sum / (n * n);
})();
/** Each layer's octave's shortest wavelength in metres (its fade's scale). */
export const PROCEDURAL_WAVELENGTHS = LAYERS.map(([sx, sy]) => {
  const {a, b} = PROCEDURAL;
  return Math.min(...[a, b, [-(a[0] + b[0]), -(a[1] + b[1])]].map(([p, q]) => 1 / Math.hypot(p * sx, q * sy)));
});

/** Layer i's procedural octave at its texture coordinate (u, v), the effective depth `de`, the footprint `foot` (m), with the `layers` tier's uniforms. */
export function proceduralGain(uniforms, i, u, v, de, foot) {
  const blur = Math.max(foot, de * uniforms.spread[i] / CAUSTIC_SPREAD);
  const contrast = PROCEDURAL.gain * Math.min(de * uniforms.focal[i] / PROCEDURAL_RAMP, 1) / Math.sqrt(1 + de * de * uniforms.wash[i])
    / (1 + (blur / (PROCEDURAL.fade * PROCEDURAL_WAVELENGTHS[i])) ** 2);
  return Math.max(1 + contrast * (proceduralRidge(u, v) - PROCEDURAL_MEAN), 0);
}

/**
 * The caustic gain at a bed point (`x`, `y`: camera-region-local grid metres) `depth` metres under its water's top, the light body at the
 * unit air direction `sun`, its look's `lean`, the waves' `phases` (wavePhases), a pixel's footprint on the bed `foot` (m), drawn at `tier`. Returns
 * {k, path, at, de, lods}: k the unfaded gain (1 where no direct light reaches), path the sun's path in the water L_s, x_s, the effective depth (the
 * depth scaled to the traced look's refraction and lean) and each drawn layer's level of detail.
 */
export function causticGain(patterns, {x, y, depth, sun, lean, phases, foot, tier}) {
  const none = {k: 1, path: 0, at: [x, y], de: 0, lods: []};
  if (!patterns || !(tier in CAUSTIC_CODES) || !(depth > 0) || !(sun[2] > 0.01)) return none;
  const eta = 1 / IOR, {cr, gMax} = sunGeometry(sun), path = depth / cr;
  const xs = x + eta * sun[0] * depth / cr, ys = y + eta * sun[1] * depth / cr;
  const de = depth * gMax * Math.max(Math.abs(lean[0]), Math.abs(lean[1])) / patterns.trace;
  const a = 1 - WARP[0] * WARP[2] * Math.sin(phases.warp[0] + WARP[0] * xs);
  const wx = xs + (Math.cos(phases.warp[0] + WARP[0] * xs) + Math.sin(phases.warp[1] + WARP[1] * ys)) * WARP[2];
  const coordinate = i => [phases.layers[i][0] + wx * LAYERS[i][0], phases.layers[i][1] + ys * LAYERS[i][1]];
  const cache = UNIFORMS.get(patterns) ?? UNIFORMS.set(patterns, {}).get(patterns), uniforms = cache[tier] ??= causticUniforms(patterns, tier), lods = [];
  let k = 1;
  if (tier === 'procedural') {
    const full = cache.layers ??= causticUniforms(patterns, 'layers');
    for (let i = 0; i < LAYERS.length; i++) { const [u, v] = coordinate(i); k += proceduralGain(full, i, u, v, de, foot) - 1; }
    k = Math.max(k, 0);
  } else {
    for (const i of TIER_LAYERS[tier]) {
      const [u, v] = coordinate(i), rate = Math.max(LAYERS[i][0] * a, LAYERS[i][1]) * patterns.size;
      const layer = layerGain(patterns, uniforms, i, u, v, rate, de, foot);
      k *= layer.k;
      lods.push(layer.lod);
    }
  }
  return {k, path, at: [xs, ys], de, lods};
}
