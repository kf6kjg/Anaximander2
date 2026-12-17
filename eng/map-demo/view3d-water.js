// View-dependent water on the 3D page (ADR 0068). A region tile with water carries a bed picture under an unlit water primitive that
// shows the baked water (what any 3D Tiles client draws); this module holds the arithmetic of the shader that draws, over the bed the
// terrain already drew, the viewer's water for the actual view: E1's fog along the view path in the water (Beer-Lambert, no refraction), the
// viewer's fresnel from the shipped reflectance table, the grid default's sky reflected about the wave normal, and the glitter. Waves come from
// the normal map the renderer generates (3d/water-normal-<hash>.png), at time 0. The pure functions mirror
// Source/Anaximander/Environment/WaterView.cs and are checked against its golden vectors (testdata/water-golden.json); the page's shader, the same
// arithmetic in GLSL, is to come (ADR 0076). Values come only from the look file's integer codes (schema 3) and the tile's property texture; no environment setting.

import {ATLAS_SIDE, CELLS, SKY_COLUMNS, SKY_ROWS, WINDOW, linearToSrgb, lookTable, regionWindow, skyTable, srgbToLinear, toneForward,
  toneInverse} from './view3d-aerial.js';

export const MIN_THICKNESS = 0.1, MIN_DOWN = 0.02, MAX_PATH = 4096, DEPTH_RANGE = 64, SLOPE_STEP = 1 / 32, MIN_ALPHA = 1 / 1024;
const FALLOFF = 0.98, LIGHT_CLAMP = 0.3, IN_SCATTER_EXPONENT = 1 / 1.7, PUNCTUAL_CLAMP = 10;
// The viewer's wave layers (big, small, medium; per metre) and sweep warp (WaterSurface.cs).
export const LAYERS = [[0.04, 0.04], [0.45, 0.9], [0.1, 0.2]];
export const WARP = [0.08, 0.02, 6];
const WATER_TEXELS = 7;
// The ocean (ADR 0070): its primitives carry a marker of 2 plus a ripple strength (1 at a coast, 0 from 256 m out, as the 2D ring's
// weight), are opaque, and the water under them is bottomless (depth OCEAN_DEPTH). The waves flatten to FAR_RIPPLE at zero strength so the open
// sea keeps a faint ripple rather than a mirror; the value is a design choice, not a viewer constant.
export const OCEAN_DEPTH = 4096, FAR_RIPPLE = 0.35;
// The bed colour assumed where the bed picture does not stand for what is behind the water, and the thresholds of bedTrust: the relative
// difference between the path to the scene behind and the flat-bed path (full trust below the first, none above the second), and the sideways
// run of that path in metres (a bed texel is 0.25 m; shadow edges are blurred over about a metre).
export const BED_REFERENCE = 0.5, TRUST_LENGTH = [0.05, 0.3], TRUST_LATERAL = [0.25, 1.5], TRUST_MIN_FLAT = 0.5;

const clamp = (v, lo, hi) => Math.min(Math.max(v, lo), hi);
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const add = (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
const scale = (a, s) => [a[0] * s, a[1] * s, a[2] * s];
const UP = [0, 0, 1];
const unit = v => { const l = Math.hypot(...v); return l > 1e-12 && Number.isFinite(l) ? scale(v, 1 / l) : UP; };

/** A wave normal with its slope scaled by the ocean's ripple strength (0..1): FAR_RIPPLE of the slope at 0, all of it at 1. */
export function flatten(w, ripple) {
  const keep = FAR_RIPPLE + (1 - FAR_RIPPLE) * clamp(Number.isNaN(ripple) ? 0 : ripple, 0, 1);
  return unit([w[0] * keep, w[1] * keep, w[2]]);
}

const smoothstep = (lo, hi, x) => { const t = clamp((x - lo) / (hi - lo), 0, 1); return t * t * (3 - 2 * t); };

/**
 * How far the bed picture at the surface point (the property texture's `bed`) stands for the colour the page really has behind the water there
 * (0..1), once the scene depth is known: 1 where the view ray reaches the bed about as far as a flat bed under the point would put it, and
 * nearly straight down (the bed texel under the point is then the one seen); 0 where it hits something else (a pit wall, a submerged object) or
 * runs far sideways. The blend is exact at the bed colour it assumes; where the assumption fails the page assumes BED_REFERENCE (a mid grey)
 * instead, which leaves the water's own effect right and lets whatever is behind show through linearly, instead of a shadow's footprint in the
 * bed picture lighting or darkening the surface.
 */
export function bedTrust(l, flat, v) {
  const mismatch = Math.abs(l - flat) / Math.max(flat, TRUST_MIN_FLAT);
  const lateral = l * Math.hypot(v[0], v[1]);
  return (1 - smoothstep(TRUST_LENGTH[0], TRUST_LENGTH[1], mismatch)) * (1 - smoothstep(TRUST_LATERAL[0], TRUST_LATERAL[1], lateral));
}

/** The depth a property code (0..1) stands for: 64 (code)^2 metres. */
export const depthOf = code01 => DEPTH_RANGE * code01 * code01;

/** The reflectance root at a view-normal cosine, linear between the table's 9 points. */
export function reflectAt(water, cosine) {
  const x = (clamp(Number.isNaN(cosine) ? 0 : cosine, -1, 1) + 1) * 4;
  const k = Math.min(Math.floor(x), 7);
  return water.reflect[k] + (water.reflect[k + 1] - water.reflect[k]) * (x - k);
}

/** The sky table (displayed, 0..1) in a direction, bilinear as the page's linear sampler reads it. */
export function skyAt(sky, light, dir) {
  const row = clamp(clamp(dir[2], -1, 1) * 8 + 8, 0, SKY_ROWS - 1);
  const column = clamp(Math.acos(clamp(dot(dir, light), -1, 1)) / Math.PI * 7, 0, SKY_COLUMNS - 1);
  const r0 = Math.min(Math.floor(row), SKY_ROWS - 2), c0 = Math.min(Math.floor(column), SKY_COLUMNS - 2);
  const fr = row - r0, fc = column - c0;
  const at = (r, c) => [0, 1, 2].map(i => sky[(r * SKY_COLUMNS + c) * 3 + i] / 255);
  const lerp = (a, b, t) => a.map((v, i) => v + (b[i] - v) * t);
  return lerp(lerp(at(r0, c0), at(r0, c0 + 1), fc), lerp(at(r0 + 1, c0), at(r0 + 1, c0 + 1), fc), fr);
}

/** The viewer's pbrPunctual specular for metallic 1 times NdotL, clamped to 0..10, per unit of light. */
export function punctual(normal, toEye, light, water) {
  const half = unit(add(light, toEye));
  const nDotL = clamp(dot(normal, light), 0.001, 1), nDotV = clamp(Math.abs(dot(normal, toEye)), 0.001, 1);
  const nDotH = clamp(dot(normal, half), 0, 1), vDotH = clamp(dot(toEye, half), 0, 1);
  const f0 = water.base;
  const r90 = clamp(Math.max(...f0) * 25, 0, 1);
  const schlick = Math.pow(1 - vDotH, 5);
  const r = water.alpha, r2 = r * r;
  const g = 2 * nDotL / (nDotL + Math.sqrt(r2 + (1 - r2) * nDotL * nDotL)) * (2 * nDotV / (nDotV + Math.sqrt(r2 + (1 - r2) * nDotV * nDotV)));
  const f = (nDotH * r2 - nDotH) * nDotH + 1;
  const d = r2 / (Math.PI * f * f);
  const common = g * d / (4 * nDotL * nDotV) * nDotL;
  return f0.map(c => clamp((c + (r90 - c) * schlick) * common, 0, PUNCTUAL_CLAMP));
}

/**
 * The page's water at one fragment (WaterView.Shade): `input` {view (unit, eye to surface, grid axes), distance, depth, lit, bed (displayed),
 * w1, w2, w3}; `look` the surface cell's aerial values, `water` its water values, `voidLook` the grid default's, `sky` the look file's table.
 * Returns {target, alpha, color}: the displayed colour over the bed `bed`, and the blend that gives it there.
 */
export function shade(input, look, water, voidLook, sky) {
  const v = input.view;
  // The path in the water: the true length along the view ray to the opaque surface behind (`input.path`, from the scene depth), or the
  // flat-bed length from the depth under the surface point where the page cannot read the scene depth.
  const flat = clamp(Math.max(input.depth, MIN_THICKNESS) / Math.max(-v[2], MIN_DOWN), MIN_THICKNESS, MAX_PATH);
  const l = Number.isFinite(input.path) ? clamp(input.path, MIN_THICKNESS, MAX_PATH) : flat;
  // How far the bed picture's colour under the surface point stands for what is seen behind the surface (bedTrust).
  const trust = Number.isFinite(input.path) ? bedTrust(l, flat, v) : 1;
  const kd = water.thick, ks = 1 / Math.max(water.light[0], LIGHT_CLAMP);
  const inScatter = Math.pow(Math.min(kd / (kd + ks) * (1 - Math.pow(FALLOFF, (kd + ks) * l)), 1), IN_SCATTER_EXPONENT);
  const transmittance = Math.pow(FALLOFF, l * kd);
  const fog = water.fog.map(srgbToLinear);
  const {w1, w2, w3} = input;
  const wavef = scale(add(add(w1, scale(w2, 0.4)), scale(w3, 0.6)), 0.5);
  const g1 = reflectAt(water, dot(v, w1)), g2 = reflectAt(water, dot(v, scale(add(w2, w3), 0.5))), g3 = reflectAt(water, dot(v, w3));
  const dx = g1 * g1 + g2 * g2 + g3 * g3, dy = reflectAt(water, dot(v, wavef));
  const k = Math.min(1, dx);
  const n = unit([wavef[0] * water.lean[0], wavef[1] * water.lean[1], wavef[2]]);
  const r = add(v, scale(n, -2 * dot(v, n)));
  const radiance = skyAt(sky, voidLook.light, r).map(c => srgbToLinear(toneInverse(voidLook, c)));
  const vdu = clamp(-2 * v[2], 0, 1);
  const glintNormal = unit(add(unit(wavef), scale(UP, Math.max(input.distance, 32) / 32 * (1 - vdu))));
  const lit = clamp(input.lit, 0, 1);
  const glint = punctual(glintNormal, scale(v, -1), water.light, water).map((c, i) => c * water.sunlit[i] * lit);
  const extra = [0, 1, 2].map(i => fog[i] * inScatter * (1 - k) + radiance[i] * k * dy + glint[i]);
  const through = transmittance * (1 - k);
  const displayed = (bed, e) => {
    const linear = through * srgbToLinear(toneInverse(look, clamp(bed, 0, 1))) + e;
    return toneForward(look, linearToSrgb(clamp(Number.isNaN(linear) ? 0 : linear, 0, 1)));
  };
  const b0 = input.bed.map(c => BED_REFERENCE + (c - BED_REFERENCE) * trust);
  const target = [0, 1, 2].map(i => displayed(b0[i], extra[i]));
  const slopeOf = (bed, e) => {
    const lo = Math.max(bed - SLOPE_STEP, 0), hi = Math.min(bed + SLOPE_STEP, 1);
    return (displayed(hi, e) - displayed(lo, e)) / (hi - lo);
  };
  const slope = clamp((slopeOf(b0[0], extra[0]) + slopeOf(b0[1], extra[1]) + slopeOf(b0[2], extra[2])) / 3, 0, 1);
  const alpha = 1 - slope;
  if (alpha < MIN_ALPHA) return {target, alpha, color: target};
  return {target, alpha, color: [0, 1, 2].map(i => clamp((target[i] - slope * b0[i]) / alpha, 0, 1))};
}

/**
 * The ocean at one fragment: the same water over a bed of nothing, bottomless, with the waves flattened by `input.ripple` (0..1). Returns the
 * displayed colour, which the opaque ocean primitive shows as it is. `input` as for `shade`, without `depth` and `bed`.
 */
export function shadeOcean(input, look, water, voidLook, sky) {
  const {ripple, ...rest} = input;
  return shade({...rest, depth: OCEAN_DEPTH, bed: [0, 0, 0], w1: flatten(input.w1, ripple), w2: flatten(input.w2, ripple),
    w3: flatten(input.w3, ripple)}, look, water, voidLook, sky).target;
}

/** The water table: WATER_TEXELS RGBA float texels per look (fog + thick, light + alpha, base + lean x, sunlit + lean y, 9 reflectance points). */
export function waterTable(parsed) {
  const data = new Float32Array(WATER_TEXELS * parsed.looks.length * 4);
  parsed.looks.forEach((look, i) => {
    const w = look.water, o = i * WATER_TEXELS * 4;
    if (!w) return;
    data.set([...w.fog, w.thick, ...w.light, w.alpha, ...w.base, w.lean[0], ...w.sunlit, w.lean[1]], o);
    data.set(w.reflect, o + 16);
  });
  return {width: WATER_TEXELS, height: parsed.looks.length, data};
}

/** Phases that keep the waves' single-precision arithmetic small: the warp's cosine and sine phases and each layer's texture offset at the
 * south-west corner of the camera's region (absolute region index `rx`, `ry`), computed in doubles. */
export function wavePhases(rx, ry) {
  const x0 = rx * 256, y0 = ry * 256, tau = 2 * Math.PI;
  const mod = (a, m) => ((a % m) + m) % m;
  return {
    warp: [mod(WARP[0] * x0, tau), mod(WARP[1] * y0, tau)],
    layers: LAYERS.map(([sx, sy]) => [mod(x0 * sx, 1), mod(y0 * sy, 1)]),
  };
}
