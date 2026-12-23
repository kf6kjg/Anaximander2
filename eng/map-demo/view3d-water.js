// View-dependent water on the 3D page (ADR 0068). A region tile with water carries a bed picture under an unlit water primitive of one flat
// colour (what any 3D Tiles client draws; ADR 0078); this module holds the arithmetic of the shader that draws, over the bed the
// terrain already drew, the viewer's water for the actual view: E1's fog along the view path in the water (Beer-Lambert, no refraction), the
// viewer's fresnel from the shipped reflectance table, the grid default's sky reflected about the wave normal, and the glitter. Waves come from
// the normal map the renderer generates (3d/water-normal-<hash>.png), at time 0. The pure functions mirror
// Source/Anaximander/Environment/WaterView.cs and are checked against its golden vectors (testdata/water-golden.json). On the three.js page
// (ADR 0076) the water is drawn by its own pass over the colour and depth of the opaque pass: `shadeOverScene` (WaterView.ShadeOverScene)
// and `waterPath` are what its GLSL (view3d-water-glsl.js) computes; `shade` with its blend is the 2D water's straight-down reference, kept with its vectors. Values come only from the look file's integer codes (schema 3) and the tile's property texture; no environment setting.

import {SHELF_METRES, pastEdge, shelfFall, shelfShare} from './view3d-shelf.js';
import {ATLAS_SIDE, CELLS, SKY_COLUMNS, SKY_ROWS, WINDOW, linearToSrgb, lookTable, regionWindow, skyTable, srgbToLinear, toneForward,
  toneInverse} from './view3d-aerial.js';

export const MIN_THICKNESS = 0.1, MIN_DOWN = 0.02, MAX_PATH = 4096, DEPTH_RANGE = 64, SLOPE_STEP = 1 / 32, MIN_ALPHA = 1 / 1024;
export const FALLOFF = 0.98;
const LIGHT_CLAMP = 0.3, IN_SCATTER_EXPONENT = 1 / 1.7, PUNCTUAL_CLAMP = 10;
// The viewer's wave layers (big, small, medium; per metre) and sweep warp (WaterSurface.cs).
export const LAYERS = [[0.04, 0.04], [0.45, 0.9], [0.1, 0.2]];
export const WARP = [0.08, 0.02, 6];
const WATER_TEXELS = 7;
// The ocean (ADR 0070): its primitives carry a marker of 2 plus a ripple strength (1 at a coast, 0 from 256 m out, as the 2D ring's
// weight), are opaque, and the water under them is bottomless (depth OCEAN_DEPTH). The waves flatten to FAR_RIPPLE at zero strength so the open
// sea keeps a faint ripple rather than a mirror; the value is a design choice, not a viewer constant.
export const OCEAN_DEPTH = 4096, FAR_RIPPLE = 0.35;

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

/** The depth a property code (0..1) stands for: 64 (code)^2 metres. */
export const depthOf = (code01, range = DEPTH_RANGE) => range * code01 * code01;
// A tile whose bed lies deeper than DEPTH_RANGE states the range its codes are in (`extras.anaximander.depthRange` of its water primitive; ADR 0076
// amended 2026-12-21), at most MAX_DEPTH_RANGE. One that states none codes to DEPTH_RANGE, and its saturated code (UNKNOWN_CODE and up) means "64 m or
// deeper, unknown": a tile written before ranges were stated. UNKNOWN_DEPTH stands for that depth, far under every bed, so the trace never meets it.
export const MAX_DEPTH_RANGE = 4096, UNKNOWN_CODE = 254.5 / 255, UNKNOWN_DEPTH = 1e4;
/** The bed's depth a tile's code gives the trace; `range` is the tile's stated range, or null (0) where it states none. */
export const bedDepth = (code01, range = null) => range > 0 ? depthOf(code01, range) : code01 >= UNKNOWN_CODE ? UNKNOWN_DEPTH : depthOf(code01);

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

// Sun glints (ADR 0076 amended). The viewer's glitter is a GGX lobe of the shipped alpha (the doubled blur multiplier, squared: about 0.0064,
// a lobe a third of a degree wide) on the wave normal. Where a pixel covers more of the waves than one texel of the normal map, the GPU's mipmaps
// average the normals: the averaged normal is flatter than any facet under it, so the sharp lobe finds no sun and the glitter shrank to a point at
// distance (and the Cesium-era page flattened the normal toward up with distance on top, the viewer's own rule for its unfiltered map). The page now
// keeps that slope as roughness instead (LEAN and Toksvig mapping): the slope variance the mip level averages away, measured once from the normal map
// itself (`lostVariance`: no shipped value), widens the lobe, alpha^2 + variance (Beckmann's m^2, the mean squared slope, which GGX's alpha matches near
// its peak). Near the camera the lobe stays the shipped one and each wave facet sparkles; far away the sparkles merge into a broad path of glitter
// toward the sun, as real water shows. The lit share multiplies it, so a shadow is a gap in the path.
/** The longest table `lostVariance` returns (a map of up to 2^(GLINT_LEVELS - 1) texels a side). */
export const GLINT_LEVELS = 14;
/** The weights of the three layers in `wavef` (w1 + 0.4 w2 + 0.6 w3) / 2: its slope variance is a quarter of theirs, weighted by their squares. */
const LAYER_WEIGHTS = [1, 0.4, 0.6];

/**
 * The slope variance the normal map's mip levels average away: for a `size` x `size` map (`rgb` bytes, row-major, three per texel, read as
 * the shader reads them: c / 255 x 2 - 1), entry L is the mean over the texels of the squared distance of a texel's (x, y) from the mean (x, y) of its
 * 2^L x 2^L block (the texel of level L that box-filtered mipmaps hold). Level 0 loses nothing. An empty table where `size` is not a power of two (no
 * widening).
 */
export function lostVariance(rgb, size) {
  const levels = Math.log2(size);
  if (!Number.isInteger(levels) || levels < 0 || levels >= GLINT_LEVELS || rgb.length < size * size * 3) return [];
  const n = size * size, x = new Float64Array(n), y = new Float64Array(n);
  for (let i = 0; i < n; i++) { x[i] = rgb[3 * i] / 255 * 2 - 1; y[i] = rgb[3 * i + 1] / 255 * 2 - 1; }
  const table = [];
  for (let level = 0; level <= levels; level++) {
    const b = 2 ** level;
    let sum = 0;
    for (let by = 0; by < size; by += b) for (let bx = 0; bx < size; bx += b) {
      let mx = 0, my = 0;
      for (let j = by; j < by + b; j++) for (let i = bx; i < bx + b; i++) { mx += x[j * size + i]; my += y[j * size + i]; }
      mx /= b * b; my /= b * b;
      for (let j = by; j < by + b; j++) for (let i = bx; i < bx + b; i++) { const dx = x[j * size + i] - mx, dy = y[j * size + i] - my; sum += dx * dx + dy * dy; }
    }
    table.push(sum / n);
  }
  return table;
}

/**
 * The mip level (log2 of texels per pixel, as the GPU picks it: the longer of the two screen steps) the shader reads a wave layer of scales `s` at, for
 * a map `size` texels a side, at camera-region-local point `local` with the warp's phases `warpPhase` and the position's screen derivatives `gx`, `gy`
 * (metres per pixel along x and y). The warp's own derivatives are included.
 */
export function layerLod(local, warpPhase, s, gx, gy, size) {
  const a = 1 - WARP[0] * WARP[2] * Math.sin(warpPhase[0] + WARP[0] * local[0]), b = WARP[1] * WARP[2] * Math.cos(warpPhase[1] + WARP[1] * local[1]);
  const step = g => Math.hypot(s[0] * (a * g[0] + b * g[1]), s[1] * g[1]) * size;
  return Math.log2(Math.max(step(gx), step(gy), 1e-30));
}

/** The lost variance at a mip level `lod` (linear between the table's levels, as trilinear filtering blends them; 0 for an empty table). */
export function lostAt(table, lod) {
  if (!table.length) return 0;
  const x = clamp(Number.isNaN(lod) ? 0 : lod, 0, table.length - 1), k = Math.min(Math.floor(x), Math.max(table.length - 2, 0));
  return table.length === 1 ? table[0] : table[k] + (table[k + 1] - table[k]) * (x - k);
}

/** The slope variance `wavef` loses from the three layers' (`lost`, in LAYERS order), its slope kept by `keep` (the ocean's coast fade; 1 elsewhere). */
export const glintVariance = (lost, keep = 1) => keep * keep * 0.25 * lost.reduce((sum, l, i) => sum + LAYER_WEIGHTS[i] * LAYER_WEIGHTS[i] * l, 0);

/** The glitter's GGX alpha widened by a lost slope variance: sqrt(alpha^2 + variance). */
export const glintAlpha = (alpha, variance) => Math.sqrt(alpha * alpha + Math.max(Number.isFinite(variance) ? variance : 0, 0));

// ADR 0076 amended. One bloom: the owner chose the open sea's sun bloom (2026-12-17: a compact bright disc with a hot centre fading
// into glitter). Near land and on a region's water the bloom was wider and without a centre because the coast fade gives those waves their full slope
// (`keep` 1) where the open sea keeps FAR_RIPPLE of it, and the glitter's width is the slope's. So the glitter everywhere reads the waves with the open sea's
// slope, GLINT_SLOPE, while the sky's reflection, the refraction and the visible waves keep the coast fade. A design value, not a viewer constant.
/** The share of the waves' slope the sun's glitter reads, everywhere: the open sea's (FAR_RIPPLE). */
export const GLINT_SLOPE = FAR_RIPPLE;

/**
 * The glitter's light conserved. The viewer clamps each texel's specular at PUNCTUAL_CLAMP, so a mirror-sharp lobe (alpha) loses the light of its
 * peak, and a supersample of the fine glitter is that much dimmer than the widened lobe (alpha' = `wide`) T5 drew: 4 to 10 times at a low sun. The gain
 * makes the widened lobe carry the light the clamped sharp lobe carries. In slope space the lobe is k P22(s), with k the specular's amplitude (Fresnel
 * times the masking over 4 n.v) and P22 integrating to 1, so its light is k. Clamped at C, a lobe whose peak k / (pi a^2) passes C keeps
 * pi a^2 C (2 q - 1), with q = sqrt(k / (pi a^2 C)) (the clamped disc and the tail outside it); else all of k. The widened lobe is given the amplitude
 * whose own clamped light equals the sharp lobe's: the same rule solved for k. With no widening the gain is 1. Returns the factor on k.
 */
export function glintGain(k, alpha, wide) {
  if (!(k > 0) || !(alpha > 0) || !(wide > 0)) return 1;
  const light = (amplitude, a) => {
    const cap = Math.PI * a * a * PUNCTUAL_CLAMP;
    return amplitude <= cap ? amplitude : cap * (2 * Math.sqrt(amplitude / cap) - 1);
  };
  const target = light(k, alpha), cap = Math.PI * wide * wide * PUNCTUAL_CLAMP;
  const amplitude = target <= cap ? target : cap * ((target / cap + 1) / 2) ** 2;
  return amplitude / k;
}

/**
 * The page's glitter: `punctual` with GGX alpha `wide` (the lobe widened by the lost slope, `glintAlpha`) and each channel's amplitude scaled by
 * `glintGain` against the shipped alpha, so averaged over the pixels its lobe covers it carries the light of a supersample of the unwidened, clamped glitter.
 */
export function glitter(normal, toEye, light, water, wide) {
  const half = unit(add(light, toEye));
  const nDotL = clamp(dot(normal, light), 0.001, 1), nDotV = clamp(Math.abs(dot(normal, toEye)), 0.001, 1);
  const nDotH = clamp(dot(normal, half), 0, 1), vDotH = clamp(dot(toEye, half), 0, 1);
  const f0 = water.base;
  const r90 = clamp(Math.max(...f0) * 25, 0, 1);
  const schlick = Math.pow(1 - vDotH, 5);
  // The masking is the sharp lobe's (its facets are the ones lit), the distribution the widened one's.
  const s2 = water.alpha * water.alpha, r2 = wide * wide;
  const g = 2 * nDotL / (nDotL + Math.sqrt(s2 + (1 - s2) * nDotL * nDotL)) * (2 * nDotV / (nDotV + Math.sqrt(s2 + (1 - s2) * nDotV * nDotV)));
  const f = (nDotH * r2 - nDotH) * nDotH + 1;
  const d = r2 / (Math.PI * f * f);
  return f0.map(c => {
    const k = (c + (r90 - c) * schlick) * g / (4 * nDotV);
    return clamp(k * glintGain(k, water.alpha, wide) * d, 0, PUNCTUAL_CLAMP);
  });
}

/** `wavef` of the three layers with each one's slope scaled by `keep` (the sum of `flatten`ed layers, as the ocean shades them). */
export const keptWavef = (w1, w2, w3, keep) => {
  const k = w => unit([w[0] * keep, w[1] * keep, w[2]]);
  return scale(add(add(k(w1), scale(k(w2), 0.4)), scale(k(w3), 0.6)), 0.5);
};

/**
 * The water at one fragment over a flat bed (WaterView.Shade): `input` {view (unit, eye to surface, grid axes), distance, depth, lit, bed (displayed),
 * w1, w2, w3}; `look` the surface cell's aerial values, `water` its water values, `voidLook` the grid default's, `sky` the look file's table.
 * Returns {target, alpha, color}: the displayed colour over the bed `bed`, and the blend that gives it there.
 */
export function shade(input, look, water, voidLook, sky) {
  const v = input.view;
  // The path in the water: the flat-bed length from the depth under the surface point.
  const l = clamp(Math.max(input.depth, MIN_THICKNESS) / Math.max(-v[2], MIN_DOWN), MIN_THICKNESS, MAX_PATH);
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
  const b0 = input.bed;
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

// The three.js page's water pass (ADR 0076, amended 2026-12-16) reads the colour and depth the opaque pass
// drew. The view ray is bent by Snell's law where it enters the water (IOR: the surface at its leaned wave normal, a pane at its face), and the
// bent ray is marched through the scene depth to its first true hit (`march`: MARCH_STEPS linear steps over MARCH_REACH times the first
// guess's reach, then REFINE_STEPS bisections, as screen-space reflections do), so the colour behind, the path in the water and its darkening all
// belong to one ray. A hit above the water's plane (for a descending ray), a march that leaves the screen, or one that finds only what stands in
// front of the ray falls back to the unbent ray (`refractedRay`). A ray that climbs to the water's top plane is bent again there, water to air,
// or reflected back into the water beyond the critical angle (`leaveWater`, `followWater`). IOR is a page constant (an owner decision: no shipped
// value). REFRACTION_ON is the page's default (0 draws the unbent ray). It was first shipped off (the owner's pre-agreed fallback, 2026-12-16):
// even marched through the clipped refraction source (view3d-planes.js), a bent ray that passes behind something under the water (a plank's drowned
// half) meets what the camera never saw, and every rule for it left the occluder's outline in the water, crawling as the camera moved. A later
// amendment (ADR 0076) turns it back on: in a region's water the bent ray is traced against the bed's height, which the tile carries (its property
// texture's depth) whether or not the camera sees it, and the bed's colour is read from the tile's drape (`traceBed`, `bedRay`); the opaque depth is
// marched only for what stands on the bed (a submerged structure), and the nearer of the two hits is taken. A march lost behind a hidden occluder
// leaves the bed's hit standing, so no band and no dark copy of the occluder appear. ?refraction=off or anax3d.setRefraction(false) draws the unbent ray.
export const IOR = 1.333, REFRACTION_ON = 1;
// The bed trace: BED_STEPS linear steps, spaced quadratically (fine near the surface, where most beds are met, and reaching the deepest
// bed the depth code can hold, DEPTH_RANGE under the top), then BED_REFINE bisections and the crossing interpolated in the bracket; a ray close to
// level is traced at most BED_MAX_PATH metres. A structure hit (the clipped source's march) is taken over the bed's only where it is nearer and
// stands more than STRUCTURE_LIFT metres above the bed there (else it is the bed as the opaque pass drew it, which the trace already has).
export const BED_STEPS = 16, BED_REFINE = 5, BED_MAX_PATH = 512, STRUCTURE_LIFT = 0.3;
// Over a tile with a deeper range the steps grow with its square root (32 at 256 m, at most BED_MOST_STEPS), so neither their length nor their number
// grows with the whole depth, and the longest path in proportion (a parent tile's bed 250 m down is met by a ray 30 degrees under the level).
export const BED_MOST_STEPS = 64;
export const bedSteps = range => clamp(Math.ceil(BED_STEPS * Math.sqrt(range / DEPTH_RANGE)), BED_STEPS, BED_MOST_STEPS);
export const bedMaxPath = range => BED_MAX_PATH * Math.max(range / DEPTH_RANGE, 1);
// The structure march's own steps and bisections (fewer than the march's: the bed needs none of it, and on software WebGL the bend's cost is per
// fragment; the pre-agreed fallback of the bed trace reduces these until refraction costs at most a quarter of a frame).
export const STRUCTURE_STEPS = 4, STRUCTURE_REFINE = 2;
// The edge fade: where the bed trace leaves the tile before it meets the bed, the tile holds no data for the ray (a neighbour's textures
// would pass the shader's sampler budget). The bed is read on past the edge at the edge's height, and the bend's share falls from 1 at the edge to
// 0 (the unbent ray) where that hit lies EXIT_FADE metres beyond it, so there is no line where the trace starts to leave the tile.
export const EXIT_FADE = 4;
// The march (owner 2026-12-16): the linear steps, the bisections that refine the first crossing, and the span of the linear steps
// as a multiple of the first guess (where the bent ray reaches as far beyond the interface as the unbent ray's scene point).
export const MARCH_STEPS = 8, REFINE_STEPS = 4, MARCH_REACH = 3;
/** The page's ocean refines its crossing further (ADR 0098): its unbent ray may end at the far side of a shelf, whose long first guess four halvings leave metres
 * wide, and a crossing behind the depth by more than the thickness is lost. */
export const OCEAN_REFINE = 8;
// A crossing is a true hit when the ray lies behind the depth read by at most max(MARCH_THICKNESS, MARCH_THICKNESS_SHARE x the depth) metres and
// that depth is no nearer than the ray's start (the ray only gains depth: anything nearer stands in front of all of it, as a plank lying on the
// water does); else it passes behind something standing in front of it (a pit's rim, a post) and the march goes on.
export const MARCH_THICKNESS = 0.5, MARCH_THICKNESS_SHARE = 0.03;
// A hit more than max(PLANE_TOLERANCE, PLANE_TOLERANCE_SHARE x its depth) metres above the water's top plane cannot be what a descending ray in the
// water meets (an object above the water, farther away): the unbent ray is followed.
export const PLANE_TOLERANCE = 0.05, PLANE_TOLERANCE_SHARE = 1e-3;
// The share of the wave normal's slope the refraction bends at: the waves were tuned for the glints, and at their full slope the
// bed, posts and shadows seen through the water swim and break into jagged copies in the owner's views; half keeps the bend on flat water.
export const REFRACT_SLOPE = 0.5;
// The least view-depth gain per metre along the bent ray for which the march is taken (below it the unbent ray is used).
export const MIN_FORWARD = 0.05;
// The band along the screen's edges (a share of the screen's width or height) over which the bend fades to the unbent ray (`edgeFade`): the march
// reads only what is on the screen, and the view slides to the unbent ray there instead of switching to it where a march first leaves the screen.
export const EDGE_FADE = 0.06;
// How many 256 m region columns the walk that finds the path in the water crosses before it calls the water infinitely deep.
export const WALK_COLUMNS = 8;
// A pane sits on a region's edge: its water is the column a step of this many metres along the view ray enters.
export const PANE_STEP = 0.05;
// A pane's flat surface (owner 2026-12-16): the Fresnel reflectance of the interface (capped at PANE_REFLECT_CAP), the sun's specular at
// PANE_GLINT of the surface's, and the meniscus: a thin line at the top edge, MENISCUS of it the sky reflected about a normal halfway between the
// face and up, over the top MENISCUS_WIDTH metres or MENISCUS_PIXELS pixels, whichever is more. Design choices, not viewer constants.
export const PANE_REFLECT_CAP = 1, PANE_GLINT = 0.25, MENISCUS = 0.6, MENISCUS_WIDTH = 0.03, MENISCUS_PIXELS = 1.5;

const reflectAbout = (v, n) => add(v, scale(n, -2 * dot(v, n)));

/** The leaned unit normal of the surface's waves (the normal the sky is reflected about and the view ray is bent at). */
export function surfaceNormal(w1, w2, w3, water) {
  const wavef = scale(add(add(w1, scale(w2, 0.4)), scale(w3, 0.6)), 0.5);
  return unit([wavef[0] * water.lean[0], wavef[1] * water.lean[1], wavef[2]]);
}

/** Snell's law from the air into the water (IOR) at an interface whose unit normal `n` faces the incoming unit ray `v`: the bent unit ray. */
export function refract(v, n) {
  const eta = 1 / IOR, c = -dot(v, n);
  const k = 1 - eta * eta * (1 - c * c);
  return add(scale(v, eta), scale(n, eta * c - Math.sqrt(Math.max(k, 0))));
}

/** The unpolarized Fresnel reflectance of the air-water interface (IOR) at the cosine between the ray and the normal facing it. */
export function fresnel(cosine) {
  const ci = clamp(Number.isNaN(cosine) ? 0 : cosine, 0, 1), eta = 1 / IOR;
  const ct = Math.sqrt(Math.max(1 - eta * eta * (1 - ci * ci), 0));
  const rs = (ci - IOR * ct) / (ci + IOR * ct), rp = (IOR * ci - ct) / (IOR * ci + ct);
  return (rs * rs + rp * rp) / 2;
}

/** The meniscus's share at a pane point `below` metres under the water's top, where a pixel spans `footprint` metres (0..MENISCUS). */
export const meniscusWeight = (below, footprint) => MENISCUS * (1 - smoothstep(0, Math.max(MENISCUS_WIDTH, MENISCUS_PIXELS * footprint), below));

/** The leaned wave normal the view ray is bent at: `surfaceNormal` with its slope scaled by REFRACT_SLOPE. */
export function refractionNormal(w1, w2, w3, water) {
  const n = surfaceNormal(w1, w2, w3, water);
  return unit([n[0] * REFRACT_SLOPE, n[1] * REFRACT_SLOPE, n[2]]);
}

/** How far behind a depth read a ray may lie and still be taken as hitting it (metres, at view depth `z`). */
export const marchThickness = z => Math.max(MARCH_THICKNESS, MARCH_THICKNESS_SHARE * z);
/** How far above the water's top plane a hit at view depth `z` may lie and still be under the water (metres). */
export const planeTolerance = z => Math.max(PLANE_TOLERANCE, PLANE_TOLERANCE_SHARE * z);

/**
 * The march of a ray through the opaque depth: from `origin` (eye-relative grid metres, at view depth `originZ`) along the unit
 * `dir`, which gains `rate` of view depth per metre, MARCH_STEPS linear steps to `span` metres. `sceneAlong(dir)` is the view depth the opaque
 * pass drew at the pixel of the camera ray `dir` (Infinity for nothing, NaN off the screen). The first step at which the ray lies behind the depth
 * read is refined by REFINE_STEPS bisections against the last step in front of it (an off-screen read counts as in front there); it is a true hit
 * when the ray lies at most `marchThickness` behind the depth read there and that depth is no nearer than `originZ`, else the ray passes behind
 * something standing in front of it and
 * the march goes on (a later step within the thickness is a hit as it is). Returns {kind: 'hit', s, sample, z, cross, crossSample} (metres along
 * `dir`, the camera ray of the hit's step and the depth read there; the crossing, interpolated linearly in the ray's gap to the depth between the
 * bracket's last read in front and the hit's (the hit's step where the read in front was nothing), and the camera ray through it, the pixel shown), {kind: 'offscreen'} (a step left the screen), or {kind: 'nothing' | 'lost', sample} (no hit: the
 * last step read nothing, or something the ray did not reach or lies behind).
 */
export function march(origin, originZ, dir, rate, span, sceneAlong, steps = MARCH_STEPS, refine = REFINE_STEPS) {
  let front = 0, frontGap = Infinity, wasFront = true, last = Infinity, lastSample = unit(origin);
  const gap = (z, s) => Number.isFinite(z) ? z - (originZ + s * rate) : Infinity;
  for (let k = 1; k <= steps; k++) {
    const s = span * k / steps;
    const sample = unit(add(origin, scale(dir, s)));
    const z = sceneAlong(sample);
    if (Number.isNaN(z)) return {kind: 'offscreen'};
    last = z;
    lastSample = sample;
    if (!(z <= originZ + s * rate)) { front = s; frontGap = gap(z, s); wasFront = true; continue; }
    let hit = s, hitSample = sample, hitZ = z, lo = front, loGap = wasFront ? frontGap : Infinity;
    if (wasFront) {
      for (let j = 0; j < refine; j++) {
        const mid = (lo + hit) / 2, m = unit(add(origin, scale(dir, mid))), zm = sceneAlong(m);
        if (!(zm <= originZ + mid * rate)) { lo = mid; loGap = gap(zm, mid); } else { hit = mid; hitSample = m; hitZ = zm; }
      }
    }
    const hitGap = originZ + hit * rate - hitZ;
    if (hitZ >= originZ && hitGap <= marchThickness(hitZ)) {
      const cross = Number.isFinite(loGap) && loGap + hitGap > 0 ? lo + (hit - lo) * loGap / (loGap + hitGap) : hit;
      return {kind: 'hit', s: hit, sample: hitSample, z: hitZ, cross, crossSample: unit(add(origin, scale(dir, cross)))};
    }
    wasFront = false;
  }
  return {kind: Number.isFinite(last) ? 'lost' : 'nothing', sample: lastSample};
}

/**
 * The ray the water pass follows behind a fragment (owner 2026-12-16): the view ray bent at the interface and marched through the
 * scene depth. `input` {view (unit, eye to fragment, grid axes), distance, forward (the camera's unit view axis), normal (the interface's unit normal
 * facing the eye: the leaned wave normal, or a pane's face), pane, sceneZ (the view depth the opaque pass drew at the fragment's pixel, Infinity for
 * nothing), top (the height of the water's top plane above the eye, metres; when absent the fragment's own height for the above-plane rule and no
 * limit for a climbing ray), on (REFRACTION_ON), share (the plane's eased share of the bend, 0..1; 1 when absent) and fade(sample) (the screen-edge
 * fade at the camera ray `sample`, `edgeFade`; 1 when absent): the bent ray is mixed with the unbent one by share x fade (direction, scene distance
 * and the camera ray shown) and refine (the bisections, REFINE_STEPS when absent; the page's ocean OCEAN_REFINE)};
 * `sceneAlong(dir)` as for `march`. The page's ocean departs from this in two places that only a screen has (ADR 0098): with nothing drawn along the unbent ray
 * what the bent ray meets fades into the deep colour instead of sliding to that ray's pixel, and near a shore at the ocean's level the ray stays bent at the
 * screen's edge, past which it meets a floor as high as what the nearest pixel on the screen shows. The march spans MARCH_REACH times the first guess (where the bent ray reaches as far beyond the interface as the
 * unbent ray's scene point; the fragment's own distance where nothing was drawn), and a climbing ray only up to the top plane. Returns {dir, scene
 * (metres along `dir` from the fragment to what is drawn, Infinity for nothing within the water), sample (the camera ray whose pixel shows),
 * refracted, reason}: the bent ray to its hit ('hit'), with nothing behind ('nothing'), or climbing to the top plane past what it did not hit
 * ('top'); the unbent ray with its own pixel where the hit lies above the water's top plane for a descending ray ('above'), the march left the
 * screen ('offscreen') or found no true hit for a descending ray ('lost'), where the bent ray gains too little view depth or with refraction off ('off').
 */
export function refractedRay(input, sceneAlong) {
  const v = input.view, d = input.distance, forward = input.forward;
  const fragZ = d * dot(v, forward);
  const scene0 = Number.isFinite(input.sceneZ) ? Math.max(d * (input.sceneZ / Math.max(fragZ, 1e-6) - 1), 0) : Infinity;
  const straight = reason => ({dir: v, scene: scene0, sample: v, refracted: false, reason});
  if (input.on === false || input.on === 0) return straight('off');
  let n = input.normal;
  if (!n || !(dot(v, n) < -1e-3)) n = input.pane ? scale(v, -1) : UP;
  const t = refract(v, n), rate = dot(t, forward);
  if (!(rate >= MIN_FORWARD)) return straight('off');
  const p = scale(v, d), top = Number.isFinite(input.top) ? input.top : p[2];
  // The first guess keeps the unbent ray's reach beyond the interface (exact for a bed parallel to the surface, or a wall parallel to the pane).
  let span = MARCH_REACH * (Number.isFinite(scene0) ? scene0 * dot(v, n) / dot(t, n) : d);
  if (t[2] > 0 && Number.isFinite(input.top)) span = Math.min(span, Math.max((top - p[2]) / t[2], 0));
  const m = march(p, fragZ, t, rate, span, sceneAlong, MARCH_STEPS, input.refine ?? REFINE_STEPS);
  const share = Number.isFinite(input.share) ? clamp(input.share, 0, 1) : 1;
  const mixed = (a, b, w) => w >= 1 ? b : unit(add(scale(a, 1 - w), scale(b, w)));
  if (m.kind === 'hit') {
    const q = scale(m.sample, m.z / dot(m.sample, forward));
    if (t[2] < 0 && q[2] > top + planeTolerance(m.z)) return straight('above');
    // The bend's share: the plane's eased share times the screen-edge fade at the shown pixel (1 for both when absent).
    const w = share * (input.fade ? clamp(input.fade(m.crossSample), 0, 1) : 1);
    if (w >= 1) return {dir: t, scene: m.cross, sample: m.crossSample, refracted: true, reason: 'hit'};
    return {dir: mixed(v, t, w), scene: Number.isFinite(scene0) ? scene0 + (m.cross - scene0) * w : m.cross, sample: mixed(v, m.crossSample, w),
      refracted: w > 0, reason: 'hit'};
  }
  if (m.kind === 'nothing') return {dir: mixed(v, t, share), scene: Infinity, sample: mixed(v, m.sample, share), refracted: share > 0, reason: 'nothing'};
  if (m.kind === 'lost' && t[2] > 0) return {dir: mixed(v, t, share), scene: Infinity, sample: mixed(v, m.sample, share), refracted: share > 0, reason: 'top'};
  return straight(m.kind);
}

/**
 * The bed trace: a ray in the water from `start` (grid metres) along the unit `dir`, against the bed of one tile. `bed` {x0, y0, size,
 * heightAt(x, y), range}: the tile's south-west corner and side (grid metres), the bed's grid height at a point of it (the page: the water's top less the
 * property texture's depth, `bedDepth`; a point outside the square is read at the square's nearest point) and the tile's depth range (DEPTH_RANGE when
 * absent). `limit` is how far the ray may run in the water (to the deepest bed under the top for a descending ray, to the top plane for a climbing
 * one). n = `bedSteps` steps at limit x (k / n)^2 (and never past where the ray leaves the tile's square, nor `bedMaxPath`); the first under the bed is refined by BED_REFINE bisections and the crossing
 * interpolated between the bracket's two gaps. Returns {kind: 'hit' | 'exit' | 'none' | 'unknown', s, point}: the hit (s metres along, the grid point),
 * the ray leaving the tile's square first ('exit', s there), or running its limit ('none'; 'unknown' where the bed there is of UNKNOWN_DEPTH). With `bounded` false the square does not stop the ray: the bed
 * beyond it is read at its edge (the edge fade of `bedRay`), or as `past` says (ADR 0098, `pastEdge` of view3d-shelf.js): 'shelf', the shelf's fall under that;
 * 'mirror', the bed mirrored at the edge.
 */
export function traceBed(start, dir, bed, limit, bounded = true, past = 'edge') {
  const leave = (o, d, lo, hi) => d > 0 ? (hi - o) / d : d < 0 ? (lo - o) / d : Infinity;
  const out = bounded ? Math.max(0, Math.min(leave(start[0], dir[0], bed.x0, bed.x0 + bed.size), leave(start[1], dir[1], bed.y0, bed.y0 + bed.size))) : Infinity;
  const reach = Math.min(Number.isFinite(limit) ? Math.max(limit, 0) : Infinity, bedMaxPath(bed.range ?? DEPTH_RANGE));
  const end = Math.min(reach, out);
  const point = s => add(start, scale(dir, s));
  const gap = s => {
    const q = point(s), {near, fold, d} = outside(q, bed), at = past === 'mirror' ? fold : near;
    return q[2] - bed.heightAt(...at) + (past === 'shelf' ? shelfFall(d) : 0);
  };
  let lo = 0, gLo = gap(0);
  const steps = bedSteps(bed.range ?? DEPTH_RANGE);
  for (let k = 1; k <= steps; k++) {
    const s = end * (k / steps) * (k / steps), g = gap(s);
    if (g > 0) { lo = s; gLo = g; continue; }
    let hi = s, gHi = g;
    for (let j = 0; j < BED_REFINE; j++) {
      const mid = (lo + hi) / 2, gm = gap(mid);
      if (gm > 0) { lo = mid; gLo = gm; } else { hi = mid; gHi = gm; }
    }
    const cross = gLo > 0 && gLo - gHi > 0 ? lo + (hi - lo) * gLo / (gLo - gHi) : hi;
    return {kind: 'hit', s: cross, point: point(cross)};
  }
  return {kind: out < reach ? 'exit' : gLo > UNKNOWN_DEPTH / 2 ? 'unknown' : 'none', s: end, point: point(end)};
}

/** A grid point against a tile's square: its nearest point there, the point mirrored at the edge it lies beyond (itself inside) and its distance from it. */
export function outside(q, bed) {
  const near = [clamp(q[0], bed.x0, bed.x0 + bed.size), clamp(q[1], bed.y0, bed.y0 + bed.size)];
  return {near, fold: near.map((c, k) => 2 * c - q[k]), d: Math.hypot(q[0] - near[0], q[1] - near[1])};
}

/** How far a ray from `start` (grid metres) along the unit `dir` may run in water whose top plane is at `top`: to the tile's depth range under the top
 * going down (the deepest bed its depth code holds, with a centimetre to spare), to the top plane going up, unbounded when level. */
export const bedLimit = (start, dir, top, range = DEPTH_RANGE) => dir[2] < 0 ? (start[2] - (top - range) + 0.01) / -dir[2] : dir[2] > 0 ? Math.max((top - start[2]) / dir[2], 0) : Infinity;

/** The bend's share at a bed hit `point` past the tile's edge (the edge fade): 1 at the edge, 0 from EXIT_FADE metres beyond it (the larger of the
 * distances outside the square along x and y). */
export const exitShare = (point, bed) => 1 - smoothstep(0, EXIT_FADE, Math.max(bed.x0 - point[0], point[0] - bed.x0 - bed.size,
  bed.y0 - point[1], point[1] - bed.y0 - bed.size, 0));

/** Whether a structure hit at grid point `q`, `cross` metres along the ray, is taken over the bed trace `b`: it is nearer than the bed's
 * hit (or the trace met no bed) and, inside the tile, stands more than STRUCTURE_LIFT above the bed there. */
export function structureFirst(cross, q, b, bed) {
  const inside = q[0] >= bed.x0 && q[0] <= bed.x0 + bed.size && q[1] >= bed.y0 && q[1] <= bed.y0 + bed.size;
  if (inside && !(q[2] > bed.heightAt(q[0], q[1]) + STRUCTURE_LIFT)) return false;
  return b.kind !== 'hit' || cross < b.s;
}

// The structure field (ADR 0076 amended). Per water plane the page draws the submerged structures from straight above and from straight
// below (view3d-field.js) into a height field of square texels: per texel the top and bottom heights of what stands there under the plane, and the colour
// seen from above, for up to two solids with the tallest stretch of open water between them (amended 2026-12-22: `layer` 0 the upper, 1 the one under it, so
// that a ray passes between a thing that floats and what it floats over; a third solid is one with the nearer of its neighbours). A hit through a column's top (or bottom) takes the column's colour; through its side, the colour shaded by the side's facing
// (`structureShade`, SIDE_AMBIENT the share of light that does not depend on the facing: a design choice, not a viewer constant). It replaces the
// screen-space structure march of the first bed trace, which lost structures behind occluders and off the screen.
//
// The bent ray walks the field's texels one by one (a grid walk, Amanatides and Woo), each texel's column a box the ray is
// intersected with exactly, so no column is stepped over however thin it is: the earlier 32 even steps along the ray (a step of about half a metre)
// passed through a plank's half metre under the water, and through a column the field held as a sheet, between two samples. The walk skips empty
// space by coarse cells of FIELD_COARSE x FIELD_COARSE texels holding the highest top and lowest bottom under them (view3d-field.js draws them), and
// walks the texels of a cell only where the ray's heights across the cell meet the cell's. FIELD_CELLS bounds the coarse cells a square's stretch
// walks (the shader's loop): past it the trace gives up (the bed shows), far beyond any stretch through water the field covers.
export const SIDE_AMBIENT = 0.4, FIELD_COARSE = 16, FIELD_CELLS = 160;
// A field serves only the water at its own plane (metres between the two): a tile's water mesh can hold surfaces at several heights (a parent tile's
// merged water), and its field is drawn for one of them.
export const FIELD_PLANE_TOLERANCE = 0.05;
/** The field for a ray from water whose top plane is at `top`: `field` where it was drawn for that plane (or says no plane), else null. */
export const fieldFor = (field, top) => (field && !(Math.abs(field.height - top) > FIELD_PLANE_TOLERANCE) ? field : null);

/**
 * The stretch [a, b] of a ray from `start` along `dir` within `box` {x0, y0, z0, x1, y1, z1} (grid metres) and [0, end]; `axis` the box face it
 * entered through at a (0 x, 1 y, 2 z; -1 where the ray starts inside). Empty when b <= a.
 */
export function fieldSpan(start, dir, box, end) {
  let a = 0, b = Number.isFinite(end) ? end : Infinity, axis = -1;
  const lo = [box.x0, box.y0, box.z0], hi = [box.x1, box.y1, box.z1];
  for (let k = 0; k < 3; k++) {
    if (dir[k] === 0) { if (start[k] < lo[k] || start[k] > hi[k]) return {a: 0, b: 0, axis}; continue; }
    const t1 = (lo[k] - start[k]) / dir[k], t2 = (hi[k] - start[k]) / dir[k];
    const near = Math.min(t1, t2), far = Math.max(t1, t2);
    if (near > a) { a = near; axis = k; }
    b = Math.min(b, far);
  }
  return {a, b, axis};
}

/**
 * The texel of the field a grid point falls in, [i, j, level], or null outside its squares. A field has one or two levels {x0, y0, texel, n}: a
 * fine square near the eye and a coarse one over the plane's water in view. The first that holds the point is read.
 */
export function fieldTexel(field, x, y) {
  for (let level = 0; level < field.levels.length; level++) {
    const f = field.levels[level];
    const i = Math.floor((x - f.x0) / f.texel), j = Math.floor((y - f.y0) / f.texel);
    if (i >= 0 && j >= 0 && i < f.n && j < f.n) return [i, j, level];
  }
  return null;
}

/**
 * What the opaque pass's depth says of a grid point: -1 where it drew what lies past the point (or nothing), so that the eye sees through it and nothing
 * stands there; 1 where it drew that very point; 0 where it cannot say (something nearer hides it, or it is off the screen: `sceneZ` NaN). `sceneZ` and `z`
 * are view depths (metres) as for `sideSeen`. A field's solid that may join several things over one another (`doubted` of view3d-field.js, amended
 * 2026-12-22) is asked this where the ray meets it; seen through, the ray goes on through the water and it is asked again, a texel further or a DOUBT_STEPS'th of
 * what is left of it in the texel, whichever is more. Where the screen cannot say, only the share of the solid the field keeps stands.
 */
export const DOUBT_STEPS = 4;
export function soundAt(sceneZ, z) {
  if (!(z > 0) || Number.isNaN(sceneZ)) return 0;
  return sceneZ > z + marchThickness(z) ? -1 : sceneZ < z - marchThickness(z) ? 0 : 1;
}

/** The solids of a field's texel from above, [{top, bottom}] by layer (grid heights; the second absent where the field holds one a texel). */
const solidsAt = (field, level, i, j) => Array.from({length: field.layers ?? 1}, (_, layer) => ({top: field.top(level, i, j, layer), bottom: field.bottom(level, i, j, layer)}));

/** Whether the grid point q lies in a solid of the field (from its bottom to its top). */
export function inColumn(field, q) {
  const t = fieldTexel(field, q[0], q[1]);
  return t !== null && solidsAt(field, t[2], t[0], t[1]).some(({top, bottom}) => q[2] <= top && q[2] >= bottom);
}

/**
 * The outward normal of a column's side at grid point q, whose texel is `size` metres: against the first moment of what the field holds at q's height
 * over the FIELD_NORMAL_REACH-texel square around it (each place inside weighs its offset), so a slanted or round side, drawn in the texels' steps, is
 * shaded by its run rather than its steps; `fallback` (an axis normal) where the moment is too small to say.
 */
export const FIELD_NORMAL_REACH = 2;
export function fieldNormal(field, q, size, fallback) {
  let gx = 0, gy = 0;
  for (let b = -FIELD_NORMAL_REACH; b <= FIELD_NORMAL_REACH; b++) {
    for (let a = -FIELD_NORMAL_REACH; a <= FIELD_NORMAL_REACH; a++) {
      if (inColumn(field, [q[0] + a * size, q[1] + b * size, q[2]])) { gx += a; gy += b; }
    }
  }
  const l = Math.hypot(gx, gy);
  return l > 0.5 ? [-gx / l, -gy / l, 0] : fallback;
}

/**
 * A walk along a ray over a square grid (Amanatides and Woo): the cells of `count` x `count` cells of side `size` from the corner (x0, y0) the ray from
 * `start` along `dir` crosses between s0 and s1 (metres along it), in order, each given to `visit(i, j, a, b, axis)` with the stretch [a, b] of the ray
 * over it and the axis of the side it came in through (0 x, 1 y; `axis` for the first cell). Stops at the first visit that returns something (returned),
 * on leaving the grid or s1 (null), or after `limit` cells (null).
 */
export function gridWalk(start, dir, x0, y0, size, count, s0, s1, axis, limit, visit) {
  const at = [start[0] + dir[0] * s0, start[1] + dir[1] * s0];
  const cell = [clamp(Math.floor((at[0] - x0) / size), 0, count - 1), clamp(Math.floor((at[1] - y0) / size), 0, count - 1)];
  const corner = [x0, y0], step = [0, 0], next = [Infinity, Infinity], delta = [Infinity, Infinity];
  for (let k = 0; k < 2; k++) {
    if (dir[k] === 0) continue;
    step[k] = dir[k] > 0 ? 1 : -1;
    next[k] = (corner[k] + (cell[k] + (dir[k] > 0 ? 1 : 0)) * size - start[k]) / dir[k];
    delta[k] = size / Math.abs(dir[k]);
  }
  let a = s0;
  for (let n = 0; n < limit; n++) {
    const b = Math.min(next[0], next[1], s1);
    const found = visit(cell[0], cell[1], a, b, axis);
    if (found) return found;
    if (b >= s1) return null;
    const k = next[0] < next[1] ? 0 : 1;
    cell[k] += step[k];
    a = next[k];
    next[k] += delta[k];
    axis = k;
    if (cell[k] < 0 || cell[k] >= count) return null;
  }
  return null;
}

// The coarse cells of a field (view3d-field.js draws them for the page): per FIELD_COARSE x FIELD_COARSE texels, the lowest bottom and the highest top of
// the texels' first solids, then of their second, [Infinity, -Infinity] where none has one. A field read back or built for a test has them worked out from its texels.
const coarseMemo = new WeakMap();
export function coarseCell(field, level, I, J) {
  if (field.coarse) return field.coarse(level, I, J);
  let memo = coarseMemo.get(field);
  if (!memo) coarseMemo.set(field, memo = new Map());
  const key = `${level},${I},${J}`;
  if (memo.has(key)) return memo.get(key);
  const n = field.levels[level].n;
  const range = [Infinity, -Infinity, Infinity, -Infinity];
  for (let j = J * FIELD_COARSE; j < Math.min((J + 1) * FIELD_COARSE, n); j++) {
    for (let i = I * FIELD_COARSE; i < Math.min((I + 1) * FIELD_COARSE, n); i++) {
      solidsAt(field, level, i, j).forEach(({top, bottom}, layer) => {
        if (top === -Infinity) return;
        range[2 * layer] = Math.min(range[2 * layer], bottom);
        range[2 * layer + 1] = Math.max(range[2 * layer + 1], top);
      });
    }
  }
  memo.set(key, range);
  return range;
}

/**
 * The stretch [a, b] of a ray within a field's square (x and y only) and [s0, s1], the axis it came in through (`axis` where it starts inside) and the
 * axis it leaves through (`exit`, -1 where it ends inside).
 */
function squareSpan(start, dir, f, s0, s1, axis) {
  let a = s0, b = s1, exit = -1;
  const lo = [f.x0, f.y0], side = f.n * f.texel;
  for (let k = 0; k < 2; k++) {
    if (dir[k] === 0) { if (start[k] < lo[k] || start[k] > lo[k] + side) return {a: 0, b: 0, axis, exit}; continue; }
    const t1 = (lo[k] - start[k]) / dir[k], t2 = (lo[k] + side - start[k]) / dir[k];
    if (Math.min(t1, t2) > a) { a = Math.min(t1, t2); axis = k; }
    if (Math.max(t1, t2) < b) { b = Math.max(t1, t2); exit = k; }
  }
  return {a, b, axis, exit};
}

/**
 * The trace of a ray in the water through the structure field (a walk over its texels): from `start` (grid metres)
 * along the unit `dir`, to `end` metres (the bed's hit, or the ray's limit). `field` {levels, box, top(level, i, j), bottom(level, i, j)}: its squares
 * [{x0, y0, texel, n}] (the south-west corner, texel side and texels per side, grid metres; `fieldTexel`; the fine square first, read first where they
 * overlap), the submerged structures' bounds {x0, y0, z0, x1, y1, z1} (null: nothing to meet), and a texel's top and bottom grid heights (its column; no
 * column where the top is -Infinity or under the bottom); a field of two `layers` holds a second solid under the first, read by a fourth argument (the
 * layer, 0 or 1), and the ray passes through the water between them. Where a solid is doubted (`field.doubted(level, i, j, layer)`, a share
 * of its height, else null), `sound(point)` (`soundAt`) says whether it is met there. Only the stretch inside `box` is walked. Returns {kind: 'none'} or {kind: 'hit', s,
 * point, texel, layer, face ('top', 'bottom' or 'side'), normal}: s metres along, the texel and the solid whose colour shows, and the face's outward
 * normal (a side's from `fieldNormal`).
 */
export function traceField(start, dir, field, end, sound = null) {
  if (!field.box) return {kind: 'none'};
  const span = fieldSpan(start, dir, field.box, end);
  if (!(span.b > span.a)) return {kind: 'none'};
  const point = s => add(start, scale(dir, s));
  const vertical = () => (dir[2] < 0 ? {face: 'top', normal: [0, 0, 1]} : {face: 'bottom', normal: [0, 0, -1]});
  const sideOf = (q, texel, k, {top, bottom}) => {
    const size = field.levels[texel[2]].texel;
    const axisNormal = [k === 0 ? -Math.sign(dir[0]) : 0, k === 1 ? -Math.sign(dir[1]) : 0, 0];
    // Read a texel's side below the top's and above the bottom's few centimetres of unevenness, else a tilted top's steps would turn the side.
    const z = Math.max(Math.min(q[2], top - size), Math.min(bottom + size, q[2]));
    return {face: 'side', normal: fieldNormal(field, [q[0], q[1], z], size, axisNormal)};
  };
  // One texel's solids, each [bottom, top] (those the coarse cell says the ray may meet), met by the ray over [a, b], entered across `axis`: the nearer's
  // entry, null, or {again}: a doubted solid the screen shows the water of, to be asked about once more from there.
  const column = (level, i, j, layers, a, b, axis) => {
    let met = null;
    for (let layer = 0; layer < 2; layer++) {
      if (!layers[layer]) continue;
      const top = field.top(level, i, j, layer), bottom = field.bottom(level, i, j, layer);
      if (!(top >= bottom)) continue;
      let enter = a, leave = b, through = false;
      if (dir[2] !== 0) {
        const t1 = (bottom - start[2]) / dir[2], t2 = (top - start[2]) / dir[2];
        if (Math.min(t1, t2) > a) { enter = Math.min(t1, t2); through = true; }
        leave = Math.min(b, Math.max(t1, t2));
      } else if (start[2] < bottom || start[2] > top) continue;
      if (enter <= leave && (!met || enter < met.enter)) met = {layer, top, bottom, enter, leave, through};
    }
    if (!met) return null;
    const {layer, top, bottom, enter, leave} = met, size = field.levels[level].texel, texel = [i, j, level], side = axis === 0 || axis === 1;
    // Through the top (or bottom): where the ray crosses its plane inside the texel, where it starts inside, and where it comes in through a texel's
    // side within one texel's side of the top (bottom): a top crossed near a texel boundary, or a step of a few centimetres between texels of one
    // tilted face, is not taken for a side.
    const q = point(enter), wall = side && !met.through && !(dir[2] < 0 ? q[2] > top - size : q[2] < bottom + size);
    const kept = sound ? field.doubted?.(level, i, j, layer) ?? null : null;
    if (kept !== null) {
      const edge = layer === 0 ? top - kept * (top - bottom) : bottom + kept * (top - bottom), says = sound(q);
      if (says < 0 || (says === 0 && !(layer === 0 ? q[2] >= edge : q[2] <= edge))) return {again: enter + Math.max((leave - enter) / DOUBT_STEPS, size)};
    }
    return {kind: 'hit', s: enter, point: q, texel, layer, ...(wall ? sideOf(q, texel, axis, {top, bottom}) : vertical())};
  };
  // One square's stretch: its coarse cells, and the texels of those the ray's heights across them meet, for the first solids or the second: a ray in the
  // water between them skips the cell.
  const walkSquare = (level, s0, s1, axis) => {
    const f = field.levels[level], cells = Math.ceil(f.n / FIELD_COARSE), size = f.texel * FIELD_COARSE;
    return gridWalk(start, dir, f.x0, f.y0, size, cells, s0, s1, axis, FIELD_CELLS, (I, J, a, b, along) => {
      const range = coarseCell(field, level, I, J);
      const za = start[2] + dir[2] * a, zb = start[2] + dir[2] * b;
      const layers = [0, 1].map(layer => range[2 * layer + 1] >= range[2 * layer] && Math.max(za, zb) >= range[2 * layer] && Math.min(za, zb) <= range[2 * layer + 1]);
      if (!layers[0] && !layers[1]) return null;
      const count = Math.min(FIELD_COARSE, f.n - I * FIELD_COARSE);
      return gridWalk(start, dir, f.x0 + I * size, f.y0 + J * size, f.texel, count, a, b, along, 2 * FIELD_COARSE + 2,
        (i, j, fa, fb, fAxis) => {
          for (;;) {
            const met = column(level, I * FIELD_COARSE + i, J * FIELD_COARSE + j, layers, fa, fb, fAxis);
            if (met?.again === undefined) return met;
            if (!(met.again <= fb)) return null;
            fa = met.again;
          }
        });
    });
  };
  // The fine square where the ray is over it, the coarse one before and after.
  const pieces = [];
  if (field.levels.length > 1) {
    const inner = squareSpan(start, dir, field.levels[0], span.a, span.b, span.axis);
    if (inner.b > inner.a) {
      const before = squareSpan(start, dir, field.levels[1], span.a, inner.a, span.axis);
      pieces.push([1, before.a, before.b, before.axis], [0, inner.a, inner.b, inner.axis]);
      // Leaving the fine square the ray comes into the coarse one's texels across the fine square's side.
      const after = squareSpan(start, dir, field.levels[1], inner.b, span.b, inner.exit);
      pieces.push([1, after.a, after.b, after.axis]);
    } else {
      const only = squareSpan(start, dir, field.levels[1], span.a, span.b, span.axis);
      pieces.push([1, only.a, only.b, only.axis]);
    }
  } else {
    const only = squareSpan(start, dir, field.levels[0], span.a, span.b, span.axis);
    pieces.push([0, only.a, only.b, only.axis]);
  }
  for (const [level, a, b, axis] of pieces) {
    if (!(b > a)) continue;
    const found = walkSquare(level, a, b, axis);
    if (found) return found;
  }
  return {kind: 'none'};
}

/**
 * The light a structure's face gets against its top's: the column's colour is what is seen from above, so a side takes it scaled by
 * (SIDE_AMBIENT + (1 - SIDE_AMBIENT) max(n . light, 0)) / (SIDE_AMBIENT + (1 - SIDE_AMBIENT) max(light.z, 0)), at most 2. `light` is the unit
 * direction toward the sun (the look's), `normal` the face's.
 */
export function structureShade(normal, light) {
  const lit = c => SIDE_AMBIENT + (1 - SIDE_AMBIENT) * Math.max(c, 0);
  return Math.min(lit(dot(normal, light)) / lit(light[2]), 2);
}

/** A displayed colour (0..1) under `structureShade`'s factor, applied in linear light. */
export const shadedColour = (colour, factor) => colour.map(c => linearToSrgb(Math.min(srgbToLinear(c) * factor, 1)));

/**
 * A side's own colour (ADR 0076 amended). The field holds what is seen from above, so a side hit took the top's colour shaded by its
 * facing (`structureShade`): not the side's own baked light (ADR 0063 bakes each face's sun, sky, local lights and traced shadows into its texture),
 * and the sunken cube's sides showed pink with refraction on where they are dark red with it off. A side hit is a point of a face that faces the eye
 * (the bent ray reached it from the eye's side), so the opaque pass has mostly drawn that very point: projected to the screen, where the opaque
 * pass's depth there lies within `sideTolerance` of the hit's view depth and the pixel is wholly covered, its colour is the side's. Elsewhere (off the
 * screen, hidden from the eye by something above the water, a pixel covered in part) the top's colour shaded by the facing stands, as before.
 * `hitZ` and `sceneZ` are view depths (metres; `sceneZ` Infinity where nothing is drawn), `coverage` the pixel's covered share (0..1), `size` the hit
 * texel's side (m), `cosine` the face normal against the unit ray from the eye to the hit. The tolerance is the march's thickness at that depth or
 * SIDE_SEEN_TEXELS texels across the face seen at that slant (the field places a side within a texel), whichever is larger.
 */
export const SIDE_SEEN_TEXELS = 2, SIDE_SEEN_SLANT = 0.25;
export const sideTolerance = (z, size, cosine) => Math.max(marchThickness(z), SIDE_SEEN_TEXELS * size / Math.max(Math.abs(cosine), SIDE_SEEN_SLANT));
export function sideSeen(hitZ, sceneZ, coverage, size, cosine) {
  return hitZ > 0 && Number.isFinite(sceneZ) && coverage >= 254.5 / 255 && Math.abs(sceneZ - hitZ) <= sideTolerance(hitZ, size, cosine);
}

/**
 * The ray a region's water follows behind a fragment with the bed trace (ADR 0076 amended): the view ray bent at the interface (as
 * `refractedRay`), traced against the tile's bed (`traceBed`), and marched through `sceneAlong` (the opaque depth) only for a structure standing
 * on the bed. `input` as for `refractedRay`, with `eye` (grid metres) and `top` (the grid height of the water's top plane); `bed` as for `traceBed`.
 * Returns refractedRay's shape, with the reason 'bed' (and `bed`, the grid point of the hit; `sample` the camera ray to it), 'structure' (the march's
 * hit, nearer and standing on the bed: `structureFirst`) or 'top' / 'nothing' (no bed within the ray's limit: climbing to the top plane, or no bed at
 * all). Where the bed trace leaves the tile's square before it meets the bed (`traced` 'exit'), the edge fade: the reason 'edge', the bent ray to
 * the bed read on past the edge at its height, mixed with the unbent ray by `share` (`exitShare`): `dir` and `scene` mixed, `sample` the unbent
 * camera ray (its pixel) and `bed` the hit's nearest point of the tile, whose colours the shown colour mixes by the share; a share of 0 is the
 * unbent ray alone. With `bed.across(x, y)` (the column at a grid point: {water, region}, its water's height or null and whether a region stands there; ADR 0098) that
 * is only what a ray does that leaves toward another region: toward the ocean at the same level it goes on over the shelf (the reason 'shelf': `bed` the point
 * met, `fold` where its colour is read and `share` the share of it the shelf keeps), an open face beyond the critical angle turns it back into the tile
 * ('mirror': `bed` the point met there), both with `whole` true (the path to the hit is all water), and any other way out is the unbent ray's ('edge' with a
 * share of 0). Where the bent ray ends over a bed of unknown depth (UNKNOWN_DEPTH: a tile written before depth ranges were stated), the reason
 * 'unknown': the unbent ray, as with refraction off, whatever the structure field holds (what stands on such a bed is then drawn whole, with no seam
 * where the known depth ends).
 */
export function bedRay(input, sceneAlong, bed, field = null) {
  field = fieldFor(field, input.top);
  const v = input.view, d = input.distance, forward = input.forward, eye = input.eye;
  const relative = {...input, top: input.top - eye[2]};
  if (input.on === false || input.on === 0) return refractedRay(relative, sceneAlong);
  const fragZ = d * dot(v, forward);
  const scene0 = Number.isFinite(input.sceneZ) ? Math.max(d * (input.sceneZ / Math.max(fragZ, 1e-6) - 1), 0) : Infinity;
  let n = input.normal;
  if (!n || !(dot(v, n) < -1e-3)) n = input.pane ? scale(v, -1) : UP;
  const t = refract(v, n), p = scale(v, d), start = add(eye, p);
  const limit = bedLimit(start, t, input.top, bed.range);
  const b = traceBed(start, t, bed, limit);
  let past = 'edge';
  if (b.kind === 'exit' && bed.across) {
    const run = k => t[k] > 0 ? ((k ? bed.y0 : bed.x0) + bed.size - start[k]) / t[k] : t[k] < 0 ? ((k ? bed.y0 : bed.x0) - start[k]) / t[k] : Infinity;
    const axis = run(0) < run(1) ? 0 : 1, beside = [b.point[0], b.point[1]];
    beside[axis] += 0.5 * Math.sign(t[axis]);
    past = pastEdge({top: input.top, across: bed.across(...beside), z: b.point[2], facing: t[axis], ior: IOR, range: bed.range});
  }
  const reach = past === 'shelf' ? limit + shelfFall(SHELF_METRES) / Math.max(-t[2], 1e-3) : limit;
  const far = b.kind === 'exit' ? past === 'open' ? {kind: 'none'} : traceBed(start, t, bed, reach, false, past) : null;
  if (b.kind === 'unknown' || far?.kind === 'unknown') return {dir: v, scene: scene0, sample: v, refracted: false, reason: 'unknown', traced: 'unknown', share: 0};
  if (field) {
    // The structure field, traced to the bed's hit (read on past the tile's edge where the trace leaves it), the nearer hit winning. The
    // field spans the plane's tiles in view, so a structure beyond the tile's edge is met as it is (no edge fade).
    const end = b.kind === 'hit' || past === 'mirror' ? b.s : far?.kind === 'hit' ? far.s : reach;
    const f = traceField(start, t, field, end, soundBy(sceneAlong, eye, forward));
    if (f.kind === 'hit') return {dir: t, scene: f.s, sample: unit(add(f.point, scale(eye, -1))), structure: f, refracted: true, reason: 'structure', traced: b.kind};
  }
  if (past === 'shelf' || past === 'mirror') {
    const met = {dir: t, sample: v, refracted: true, reason: past, traced: 'exit'};
    if (far.kind !== 'hit') return {...met, scene: Infinity, whole: past === 'mirror'};
    const {fold, d} = outside(far.point, bed);
    return {...met, scene: far.s, whole: true, ...(past === 'shelf' ? {bed: far.point, fold, share: shelfShare(d)} : {bed: [...fold, far.point[2]], share: 1})};
  }
  if (b.kind === 'exit') {
    const share = far.kind === 'hit' ? exitShare(far.point, bed) : 0;
    if (!(share > 0)) return {dir: v, scene: scene0, sample: v, refracted: false, reason: 'edge', traced: 'exit', share: 0};
    const dir = share >= 1 ? t : unit(add(scale(v, 1 - share), scale(t, share)));
    const scene = Number.isFinite(scene0) ? scene0 + (far.s - scene0) * share : far.s;
    const edge = [clamp(far.point[0], bed.x0, bed.x0 + bed.size), clamp(far.point[1], bed.y0, bed.y0 + bed.size), far.point[2]];
    return {dir, scene, sample: v, bed: edge, share, refracted: true, reason: 'edge', traced: 'exit'};
  }
  const rate = dot(t, forward);
  // Without the field (the C# reference's rule): the screen-space march for a structure standing on the bed.
  if (!field && rate >= MIN_FORWARD) {
    let span = MARCH_REACH * (Number.isFinite(scene0) ? scene0 * dot(v, n) / dot(t, n) : d);
    if (t[2] > 0) span = Math.min(span, Math.max((input.top - start[2]) / t[2], 0));
    const m = march(p, fragZ, t, rate, span, sceneAlong, STRUCTURE_STEPS, STRUCTURE_REFINE);
    if (m.kind === 'hit') {
      const q = add(eye, scale(m.sample, m.z / dot(m.sample, forward)));
      const above = t[2] < 0 && q[2] > input.top + planeTolerance(m.z);
      if (!above && structureFirst(m.cross, q, b, bed)) return {dir: t, scene: m.cross, sample: m.crossSample, refracted: true, reason: 'structure', traced: b.kind};
    }
  }
  if (b.kind === 'hit') return {dir: t, scene: b.s, sample: unit(add(b.point, scale(eye, -1))), bed: b.point, refracted: true, reason: 'bed', traced: 'hit'};
  return {dir: t, scene: Infinity, sample: unit(add(b.point, scale(eye, -1))), refracted: true, reason: t[2] > 0 ? 'top' : 'nothing', traced: 'none'};
}

/** `traceField`'s `sound` from the opaque depth `sceneAlong` (as for `bedRay`), the eye and the unit forward direction. */
const soundBy = (sceneAlong, eye, forward) => q => { const r = add(q, scale(eye, -1)); return soundAt(sceneAlong(unit(r)), dot(r, forward)); };

/** The share of the bend a pixel at screen position (u, v) (0..1 across the screen) keeps: 0 at the screen's edge, 1 from EDGE_FADE inwards. */
export const edgeFade = (u, v) => smoothstep(0, EDGE_FADE, Math.min(u, 1 - u, v, 1 - v));

/**
 * The second bend (owner 2026-12-16): a ray `t` climbing in the water leaves through the top plane, where the surface's unit normal is `n` (upward:
 * the leaned wave normal, or up where that does not face the ray). Snell's law from the water into the air (n = 1 / IOR) gives the ray in the air;
 * beyond the critical angle it is totally reflected back into the water (about `n`; mirrored in the flat plane where that would not descend).
 * Returns {dir, reflected}.
 */
export function leaveWater(t, n) {
  let c = dot(t, n);
  if (!(c > 1e-3)) { n = UP; c = t[2]; }
  const k = 1 - IOR * IOR * (1 - c * c);
  if (k < 0) {
    const r = add(t, scale(n, -2 * c));
    return {dir: r[2] < 0 ? r : [t[0], t[1], -t[2]], reflected: true};
  }
  return {dir: add(scale(t, IOR), scale(n, Math.sqrt(k) - IOR * c)), reflected: false};
}

/**
 * The displayed colour of the page's ocean where a ray in the air meets it beyond an open face over the void (item 4): the ocean's own
 * shading with flat waves, bottomless (`shadeOverScene` under the void's look, lit), seen along `dir` from `distance` metres.
 */
export const oceanSeen = (dir, distance, voidLook, sky) =>
  shadeOverScene({view: dir, distance, path: null, lit: 1, behind: [0, 0, 0], w1: UP, w2: UP, w3: UP}, voidLook, voidLook.water, voidLook, sky);

/**
 * The whole followed path behind a water fragment (the water pass's GLSL `main`): the bent ray (`refractedRay`), its walk through
 * the water (`waterPath`), the second bend where it leaves through the top plane (`leaveWater`: the ray in the air marched to its hit, else the sky
 * along it; or, totally reflected, marched and walked on inside the water to what it meets, a side exit, or the deep colour), and what lies beyond
 * an open face (no bend there: what was drawn, or over the void the ocean where the ray descends onto it, else the sky; without an ocean, nothing).
 * `input` as for `refractedRay` with `eye` (grid metres), `top` (the grid height of the fragment column's water) and `ocean` (the ocean's height, or
 * null); `scene` {sceneAlong, sceneBelow (as sceneAlong, for the scene clipped at the water's plane, which the ray in the water reads: the page's
 * refraction source; sceneAlong when absent), waterIn (as for `waterPath`), exitNormal(point) (the surface's upward unit normal at a grid point on the
 * top plane), voidAt(cx, cy) (true where a column holds no region), bed (as for `bedRay`) and field (the plane's structure field, as for
 * `traceField`; with it a structure is found by the field, not the march, in the bent and the totally reflected ray)}; `input.sceneZ` is then
 * sceneBelow's at the fragment. Returns {path (Infinity: infinitely deep), seen, behind: {sample} (the camera ray whose
 * pixel shows), {bed} (a bed point), {structure} (traceField's hit), {sky} (the direction of the sky shown) or {ocean: {dir, distance}} or null, ray (refractedRay's), bend (leaveWater's or null), and
 * after a second bend `march` (the kind of the march in the air or of the reflected ray) and, totally reflected, `inside` (where its walk ended);
 * where the ray leaves the water into the air, through the top or an open face, `air` {from, dir, length}: the leg beyond, from where it
 * leaves to what it meets (Infinity: the sky), which the page hazes from there as the haze pass would (the haze pass hazes the eye's stretch to the water)}.
 */
export function followWater(input, scene) {
  const {sceneAlong, waterIn, exitNormal, voidAt} = scene;
  // In the water the ray reads the refraction source (the scene clipped at the water's plane, view3d-planes.js); in the air, the whole scene.
  const sceneBelow = scene.sceneBelow ?? sceneAlong;
  // A region's water traces its bent ray against the tile's bed (`bedRay`); the ocean and a client without the bed march the scene.
  const bed = scene.bed ?? null;
  // The plane's structure field (`traceField`), where the page drew one; without it, the march finds structures (the C# reference's rule).
  const field = bed ? fieldFor(scene.field ?? null, input.top) : null;
  const eye = input.eye, forward = input.forward, ocean = Number.isFinite(input.ocean) ? input.ocean : null;
  const ray = bed ? bedRay(input, sceneBelow, bed, field) : refractedRay({...input, top: input.top - eye[2]}, sceneBelow);
  const start = add(eye, scale(input.view, input.distance));
  // What a ray shows where it leaves through an open face (or ends with nothing behind): `from` the point it was walked from, `before` the
  // distance from the eye to there, `walk` its walk, `along` and `what` what was found along it ({sample}: a camera ray's pixel, or {bed}: the
  // grid point of the bed, whose colour is the tile's drape there; with `share` too, the edge fade: the bed's colour mixed with the sample's).
  // `air` {from, dir, length} is the leg in the air beyond an open face (length Infinity: to the sky), which the page hazes from there.
  const beyond = (from, before, dir, walk, along, what) => {
    if (walk.exit === 'scene') return {seen: true, behind: what};
    if (walk.exit !== 'face') return {seen: false, behind: null};
    const leaves = add(from, scale(dir, walk.path)), air = length => ({air: {from: leaves, dir, length}});
    if (ocean !== null && dir[2] < 0) {
      const h = (ocean - from[2]) / dir[2], x = add(from, scale(dir, h));
      if (h >= walk.path && !(along <= h) && voidAt(Math.floor(x[0] / 256), Math.floor(x[1] / 256))) return {seen: true, behind: {ocean: {dir, distance: before + h}}, ...air(h - walk.path)};
    }
    if (Number.isFinite(along)) return {seen: true, behind: what, ...air(along - walk.path)};
    if (ocean !== null && dir[2] >= 0) return {seen: true, behind: {sky: dir}, ...air(Infinity)};
    return {seen: false, behind: null};
  };
  // The edge fade (bedRay's 'edge'): the bed's colour mixed with the unbent ray's pixel by the share.
  // Where nothing was drawn there the bed's colour shows alone: such a pixel holds the clear colour, the sky's (ADR 0098).
  const edgeOr = what => ray.reason === 'edge' ? {...what, sample: ray.sample, share: ray.share, alone: !Number.isFinite(input.sceneZ)} : what;
  // Past the tile's edge over the shelf, or mirrored in an open face, the whole path is known to lie in the water (ADR 0098).
  if (ray.whole) return Number.isFinite(ray.scene) ? {path: ray.scene, seen: true, behind: {bed: ray.bed, share: ray.share}, ray, bend: null}
    : {path: Infinity, seen: false, behind: null, ray, bend: null};
  const walk = waterPath(start, ray.dir, input.top, ray.scene, waterIn);
  // Over a bed of unknown depth the ray is the one drawn with refraction off, its exit from the water included.
  const off = input.on === false || input.on === 0 || ray.reason === 'unknown';
  if (walk.exit !== 'top') {
    const shown = beyond(start, input.distance, ray.dir, walk, ray.scene, ray.structure ? {structure: ray.structure} : ray.bed ? edgeOr({bed: ray.bed}) : {sample: ray.sample});
    return {path: shown.seen ? walk.path : Infinity, ...shown, ray, bend: null};
  }
  // Refraction off: the T3 rule, the ray leaves unbent (what was drawn along it, or the sky).
  const leaves = add(start, scale(ray.dir, walk.path));
  if (off) return {path: walk.path, seen: true, behind: Number.isFinite(ray.scene) ? {sample: ray.sample} : {sky: ray.dir}, ray, bend: null,
    air: {from: leaves, dir: ray.dir, length: Number.isFinite(ray.scene) ? ray.scene - walk.path : Infinity}};
  const e = leaves, er = add(e, scale(eye, -1));
  const bend = leaveWater(ray.dir, exitNormal(e));
  const along2 = bend.reflected ? sceneBelow : sceneAlong;
  const ez = dot(er, forward), rate = dot(bend.dir, forward), eZ = along2(unit(er));
  const reach = MARCH_REACH * (Number.isFinite(eZ) && eZ > ez && rate > 0 ? (eZ - ez) / rate : Math.hypot(...er));
  const m = rate >= MIN_FORWARD ? march(er, ez, bend.dir, rate, reach, along2) : {kind: 'off'};
  const q = m.kind === 'hit' ? scale(m.sample, m.z / dot(m.sample, forward)) : null;
  if (!bend.reflected) {
    // Into the air: what the bent ray meets above the water, else the sky along it.
    const hit = q && !(q[2] < er[2] - planeTolerance(m.z));
    return {path: walk.path, seen: true, behind: hit ? {sample: m.crossSample} : {sky: bend.dir}, ray, bend, march: m.kind,
      air: {from: e, dir: bend.dir, length: hit ? m.cross : Infinity}};
  }
  // Totally reflected: on inside the water from the top plane, to what the march meets under the plane, a side exit, or the deep colour.
  const hit = q && !(q[2] > er[2] + planeTolerance(m.z));
  let along = hit ? m.cross : Infinity, what = {sample: hit ? m.crossSample : null};
  // With the bed, the reflected ray is traced against it too: the bed's hit unless a structure stands nearer; the march alone where the
  // trace leaves the tile, or ends over a bed of unknown depth.
  const limit2 = bed ? bedLimit(e, bend.dir, input.top, bed.range) : 0;
  const b2 = bed ? traceBed(e, bend.dir, bed, limit2) : null, known = b2 && b2.kind !== 'exit' && b2.kind !== 'unknown';
  const f2 = field ? traceField(e, bend.dir, field, b2?.kind === 'hit' ? b2.s : limit2, soundBy(sceneBelow, eye, forward)) : null;
  if (f2?.kind === 'hit') {
    along = f2.s;
    what = {structure: f2};
  } else if (known && field) {
    along = b2.kind === 'hit' ? b2.s : Infinity;
    what = b2.kind === 'hit' ? {bed: b2.point} : {sample: null};
  } else if (known) {
    if (!(hit && structureFirst(m.cross, add(eye, q), b2, bed))) {
      along = b2.kind === 'hit' ? b2.s : Infinity;
      what = b2.kind === 'hit' ? {bed: b2.point} : {sample: null};
    }
  }
  const walk2 = waterPath(e, bend.dir, e[2], along, waterIn);
  const shown = beyond(e, input.distance + walk.path, bend.dir, walk2, along, what);
  return {path: shown.seen ? walk.path + walk2.path : Infinity, ...shown, ray, bend, march: m.kind, inside: walk2.exit, ...(b2 ? {traced: b2.kind} : {})};
}

/**
 * The page's water over the scene behind it (WaterView.ShadeOverScene): `input` {view (unit, eye to fragment, grid axes), distance,
 * path (metres of water along the followed ray to what is seen behind it, or null, NaN or Infinity where nothing lies behind within the water:
 * infinitely deep), lit, behind (the displayed colour the opaque pass drew at the sample, or the sky along the ray), w1, w2, w3, pane (a side
 * pane: an open face of the water with a flat surface: no waves, only the Fresnel reflection of the sky, a faint sun specular and the meniscus),
 * normal (a pane's face normal facing the eye; the view's reverse when absent), meniscus (the meniscus's share, `meniscusWeight`), glintVariance (the
 * slope variance the surface's mip level averaged away, `glintVariance`; 0 when absent), glintSlope (the share of the layers' slope the
 * glitter reads, GLINT_SLOPE on the page; absent: the earlier glitter, which the C# golden vectors hold), raw ([r1, r2, r3], the layers
 * before the coast fade flattened them, which the glitter reads with `glintSlope`; w1, w2, w3 when absent) and sun (the sun's specular's share,
 * 0 for `?water=nosun`; 1 when absent)}. Returns the displayed colour, written over the scene as it is.
 */
export function shadeOverScene(input, look, water, voidLook, sky) {
  const v = input.view;
  const l = input.path !== null && Number.isFinite(input.path) ? clamp(input.path, MIN_THICKNESS, MAX_PATH) : MAX_PATH;
  const kd = water.thick, ks = 1 / Math.max(water.light[0], LIGHT_CLAMP);
  const inScatter = Math.pow(Math.min(kd / (kd + ks) * (1 - Math.pow(FALLOFF, (kd + ks) * l)), 1), IN_SCATTER_EXPONENT);
  const transmittance = Math.pow(FALLOFF, l * kd);
  const fog = water.fog.map(srgbToLinear);
  const radianceOf = dir => skyAt(sky, voidLook.light, dir).map(c => srgbToLinear(toneInverse(voidLook, c)));
  let extra, through;
  if (input.pane) {
    const given = input.normal && Math.hypot(...input.normal) > 1e-12 ? input.normal : null;
    const n = given ? unit(given) : scale(v, -1);
    const f = Math.min(fresnel(-dot(v, n)), PANE_REFLECT_CAP);
    const radiance = radianceOf(reflectAbout(v, n));
    const lit = clamp(Number.isNaN(input.lit) ? 0 : input.lit, 0, 1) * (input.sun === undefined ? 1 : clamp(input.sun, 0, 1));
    const glint = punctual(n, scale(v, -1), water.light, water).map((c, i) => c * water.sunlit[i] * lit * PANE_GLINT);
    extra = [0, 1, 2].map(i => fog[i] * inScatter * (1 - f) + radiance[i] * f + glint[i]);
    through = transmittance * (1 - f);
    const m = clamp(Number.isFinite(input.meniscus) ? input.meniscus : 0, 0, 1);
    if (m > 0) {
      const curve = radianceOf(reflectAbout(v, unit(add(n, UP))));
      extra = extra.map((c, i) => c * (1 - m) + curve[i] * m);
      through *= 1 - m;
    }
  } else {
    const {w1, w2, w3} = input;
    const wavef = scale(add(add(w1, scale(w2, 0.4)), scale(w3, 0.6)), 0.5);
    const g1 = reflectAt(water, dot(v, w1)), g2 = reflectAt(water, dot(v, scale(add(w2, w3), 0.5))), g3 = reflectAt(water, dot(v, w3));
    const dx = g1 * g1 + g2 * g2 + g3 * g3, dy = reflectAt(water, dot(v, wavef));
    const k = Math.min(1, dx);
    const n = surfaceNormal(w1, w2, w3, water);
    const radiance = radianceOf(reflectAbout(v, n));
    // The glitter: on the wave normal itself, not flattened toward up with distance, its lobe widened by the slope the pixel's mip level
    // averaged away (`glintVariance`, 0 when absent).
    const lit = clamp(input.lit, 0, 1) * (input.sun === undefined ? 1 : clamp(input.sun, 0, 1));
    // With `glintSlope` the glitter reads the layers with that share of their slope (GLINT_SLOPE on the page) and conserves the
    // clamped sharp lobe's light (`glitter`); without it, T5's rule, which the C# reference's golden vectors hold. `sun` 0 turns the sun's specular off.
    const wide = glintAlpha(water.alpha, input.glintVariance ?? 0);
    const glint = (Number.isFinite(input.glintSlope)
      ? glitter(unit(keptWavef(...(input.raw ?? [w1, w2, w3]), input.glintSlope)), scale(v, -1), water.light, water, wide)
      : punctual(unit(wavef), scale(v, -1), water.light, {...water, alpha: wide})).map((c, i) => c * water.sunlit[i] * lit);
    extra = [0, 1, 2].map(i => fog[i] * inScatter * (1 - k) + radiance[i] * k * dy + glint[i]);
    through = transmittance * (1 - k);
  }
  return [0, 1, 2].map(i => {
    const linear = through * srgbToLinear(toneInverse(look, clamp(input.behind[i], 0, 1))) + extra[i];
    return toneForward(look, linearToSrgb(clamp(Number.isNaN(linear) ? 0 : linear, 0, 1)));
  });
}

/**
 * The path of a view ray in the water (the walk the water pass's GLSL does): from the fragment at `start` (grid metres) along `v` (unit), the
 * water standing in each 256 m column at `waterIn(cx, cy)` metres (null for a column with none), `top` the water height of the fragment's own
 * column, and `scene` the distance from the fragment to what the opaque pass drew behind it (Infinity for nothing). Returns {path, seen, sky}:
 * `seen` is true when the path ends at something to show through the water: what was drawn (in the water, or beyond an open face it leaves
 * through), or the water's top plane, which a climbing ray leaves through into the air (no refraction there and no total internal reflection:
 * what lies beyond shows, and `sky` is true when nothing was drawn there, so the sky along the ray is what shows). `seen` is false when nothing lies
 * behind (it leaves through an open face into the void, or runs WALK_COLUMNS columns): infinitely deep. `exit` says where the path ends: 'scene'
 * (what was drawn), 'top' (the top plane), 'face' (an open face into the air) or 'deep' (nothing: infinitely deep). Since the bed trace the page
 * bends a ray again where it leaves through the top plane (`followWater`); this walk only finds where it does.
 */
export function waterPath(start, v, top, scene, waterIn) {
  const big = 1e30;
  let cx = Math.floor((start[0] + v[0] * PANE_STEP) / 256), cy = Math.floor((start[1] + v[1] * PANE_STEP) / 256);
  const delta = [v[0] !== 0 ? 256 / Math.abs(v[0]) : big, v[1] !== 0 ? 256 / Math.abs(v[1]) : big];
  const next = [v[0] > 0 ? ((cx + 1) * 256 - start[0]) / v[0] : v[0] < 0 ? (cx * 256 - start[0]) / v[0] : big,
    v[1] > 0 ? ((cy + 1) * 256 - start[1]) / v[1] : v[1] < 0 ? (cy * 256 - start[1]) / v[1] : big];
  const seen = Number.isFinite(scene);
  let h = top;
  for (let i = 0; i < WALK_COLUMNS; i++) {
    const out = Math.min(next[0], next[1]);
    const up = v[2] > 0 ? Math.max((h - start[2]) / v[2], 0) : big;
    if (scene <= out && scene <= up) return {path: scene, seen, sky: false, exit: 'scene'};
    if (v[2] > 0 && up <= out) return {path: up, seen: true, sky: !seen, exit: 'top'};
    if (out >= big) break;
    if (next[0] < next[1]) { cx += Math.sign(v[0]); next[0] += delta[0]; } else { cy += Math.sign(v[1]); next[1] += delta[1]; }
    const height = waterIn(cx, cy);
    if (height === null || start[2] + v[2] * out >= height) return {path: out, seen, sky: false, exit: 'face'};
    h = height;
  }
  return {path: Infinity, seen: false, sky: false, exit: 'deep'};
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

// Bed caustics (ADR 0087). The waves focus the sun's light on the bed: a gain on the bed's baked sun share (the tile's `sun`
// property, `f`), C' = C (1 + (k' - 1) f) in linear light, so the bed's mean light is the bake's. The sun's ray to a bed point p, `depth` metres under
// the water's top, crossed the flat surface at x_s = p + l_r depth / l_r.z (l_r the refracted direction to the sun). A wave slope s there moves where
// the ray lands on the bed by depth G s, G the derivative of the refracted ray's horizontal run per metre of depth with the slope (worked out from
// Snell's law about the flat normal, ADR 0087: G = g0 I + g1 l_xy l_xy^T, g0 = (cos θr - η cos θi) / cos θr, g1 = η (η - η² cos θi / cos θr) / cos² θr,
// η = 1 / IOR, l the air direction to the sun; for a vertical sun G = (1 - 1 / IOR) I). The page's waves focus within about a metre, past which a ray
// bundle folds over and no local reading of the slope predicts the network; the gain k is read from per-layer photon patterns (view3d-caustics.js,
// which retired the earlier linear divergence model) and fades with the share of the sunlight that reaches the bed unscattered,
// k' = 1 + (k - 1) 0.98^(kd L_s).
/** The share of the sunlight that reaches the bed unscattered along the sun's path `path` in water of extinction `kd` (the viewer's 0.98^(kd L)). */
export const causticFade = (kd, path) => Math.pow(FALLOFF, Math.max(kd, 0) * Math.max(path, 0));

/** The factor on the bed's linear colour: 1 + (k' - 1) f with k' = 1 + (k - 1) fade, f the bed's sun share (0..1). */
export const causticFactor = (k, fade, share) => 1 + (k - 1) * fade * clamp(share, 0, 1);
