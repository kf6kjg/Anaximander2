// View-dependent water on the 3D page (ADR 0068). A region tile with water carries a bed picture under an unlit water primitive that
// shows the baked water (what any 3D Tiles client draws); this module gives that primitive a CesiumJS custom shader which draws, over the bed the
// terrain already drew, the viewer's water for the actual view: E1's fog along the view path in the water (Beer-Lambert, no refraction), the
// viewer's fresnel from the shipped reflectance table, the grid default's sky reflected about the wave normal, and the glitter. Waves come from
// the normal map the renderer generates (3d/water-normal-<hash>.png), at time 0. The pure functions mirror
// Source/Anaximander/Environment/WaterView.cs and are checked against its golden vectors (testdata/water-golden.json); the GLSL below is the
// same arithmetic. Values come only from the look file's integer codes (schema 3) and the tile's property texture; no environment setting.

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

// The custom shader. Grid positions are relative to the camera's region, as in the aerial pass, so single precision holds.
export const FRAGMENT_SHADER = `
const float W_MIN_THICKNESS = ${MIN_THICKNESS.toFixed(4)};
float w_s2l(float c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float w_l2s(float c) { return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
int w_lookAt(vec3 p) {
  vec2 off = floor(p.xy / 256.0);
  vec2 local = p.xy - off * 256.0;
  vec2 reg = u_wCamRegion + off - u_wWindow;
  if (reg.x < 0.0 || reg.y < 0.0 || reg.x > ${WINDOW - 1}.0 || reg.y > ${WINDOW - 1}.0) return int(u_wVoid + 0.5);
  vec4 r = texelFetch(u_wRegionTex, ivec2(reg), 0);
  if (r.z < 0.0) return int(r.x + 0.5);
  int slot = int(r.z + 0.5);
  ivec2 c = ivec2(clamp(floor(local / 4.0), 0.0, ${CELLS - 1}.0));
  vec4 v = texelFetch(u_wCellTex, ivec2((slot % ${ATLAS_SIDE}) * ${CELLS} + c.x, (slot / ${ATLAS_SIDE}) * ${CELLS} + c.y), 0);
  return int(v.r * 255.0 + 0.5) + 256 * int(v.g * 255.0 + 0.5);
}
float w_toneOf(int look, int k) { return texelFetch(u_wLookTex, ivec2(11 + k / 4, look), 0)[k - (k / 4) * 4]; }
float w_toneForward(int look, float e) {
  float x = clamp(e, 0.0, 1.0) * 16.0;
  int k = min(int(floor(x)), 15);
  float a = w_toneOf(look, k), b = w_toneOf(look, k + 1);
  return a + (b - a) * (x - float(k));
}
float w_toneInverse(int look, float d) {
  float a = w_toneOf(look, 0);
  if (d <= a) return 0.0;
  for (int k = 0; k < 16; k++) {
    float b = w_toneOf(look, k + 1);
    if (d <= b) { float span = b - a; return (float(k) + (span > 0.0 ? (d - a) / span : 0.0)) / 16.0; }
    a = b;
  }
  return 1.0;
}
vec4 w_water(int look, int t) { return texelFetch(u_wWaterTex, ivec2(t, look), 0); }
float w_reflectAt(int look, float cosine) {
  float x = (clamp(cosine, -1.0, 1.0) + 1.0) * 4.0;
  int k = min(int(floor(x)), 7);
  float a = w_water(look, 4 + k / 4)[k - (k / 4) * 4];
  int k1 = k + 1;
  float b = w_water(look, 4 + k1 / 4)[k1 - (k1 / 4) * 4];
  return a + (b - a) * (x - float(k));
}
vec3 w_skyOf(vec3 dir) {
  vec3 light = texelFetch(u_wLookTex, ivec2(1, int(u_wVoid + 0.5)), 0).xyz;
  float row = clamp(dir.z, -1.0, 1.0) * 8.0 + 8.0;
  float column = acos(clamp(dot(dir, light), -1.0, 1.0)) / 3.14159265 * 7.0;
  return texture(u_wSkyTex, vec2((column + 0.5) / ${SKY_COLUMNS}.0, (row + 0.5) / ${SKY_ROWS}.0)).rgb;
}
vec3 w_punctual(vec3 normal, vec3 toEye, vec3 light, vec3 f0, float r) {
  vec3 half_ = normalize(light + toEye);
  float nDotL = clamp(dot(normal, light), 0.001, 1.0), nDotV = clamp(abs(dot(normal, toEye)), 0.001, 1.0);
  float nDotH = clamp(dot(normal, half_), 0.0, 1.0), vDotH = clamp(dot(toEye, half_), 0.0, 1.0);
  float r90 = clamp(max(f0.r, max(f0.g, f0.b)) * 25.0, 0.0, 1.0);
  float schlick = pow(1.0 - vDotH, 5.0);
  float r2 = r * r;
  float g = 2.0 * nDotL / (nDotL + sqrt(r2 + (1.0 - r2) * nDotL * nDotL)) * (2.0 * nDotV / (nDotV + sqrt(r2 + (1.0 - r2) * nDotV * nDotV)));
  float f = (nDotH * r2 - nDotH) * nDotH + 1.0;
  float d = r2 / (3.14159265 * f * f);
  float common_ = g * d / (4.0 * nDotL * nDotV) * nDotL;
  return clamp((f0 + (vec3(r90) - f0) * schlick) * common_, 0.0, 10.0);
}
float w_displayed(int look, float through, float bed, float e) {
  float linear = through * w_s2l(w_toneInverse(look, clamp(bed, 0.0, 1.0))) + e;
  return w_toneForward(look, w_l2s(clamp(linear, 0.0, 1.0)));
}
float w_slope(int look, float through, float bed, float e) {
  float lo = max(bed - ${SLOPE_STEP}, 0.0), hi = min(bed + ${SLOPE_STEP}, 1.0);
  return (w_displayed(look, through, hi, e) - w_displayed(look, through, lo, e)) / (hi - lo);
}
vec3 w_wave(vec2 local, int layer, vec2 phase, vec2 s) {
  float wx = local.x + (cos(u_wPhase.x + ${WARP[0]} * local.x) + sin(u_wPhase.y + ${WARP[1]} * local.y)) * ${WARP[2]}.0;
  return texture(u_wNormal, phase + vec2(wx * s.x, local.y * s.y)).xyz * 2.0 - 1.0;
}

void fragmentMain(FragmentInput fsInput, inout czm_modelMaterial material) {
  // Only the water primitive has the marker; elsewhere this shader is not used.
  float marker = fsInput.attributes.anaxwater;
  if (u_wMode < 0.5 || marker < 0.5) return;
  vec3 pe = fsInput.attributes.positionEC;
  vec3 g = u_wEyeToGrid * pe;
  float dist = length(g);
  vec3 v = g / max(dist, 1.0e-6);
  vec3 p = u_wCamLocal + g;
  int look = w_lookAt(p);
  int voidLook = int(u_wVoid + 0.5);
  vec4 t0 = w_water(look, 0), t1 = w_water(look, 1), t2 = w_water(look, 2), t3 = w_water(look, 3);
  vec3 fogLinear = vec3(w_s2l(t0.r), w_s2l(t0.g), w_s2l(t0.b));
  float kd = t0.a, ks = 1.0 / max(t1.x, 0.3);
  bool ocean = marker > 1.5;
  float ripple = clamp(marker - 2.0, 0.0, 1.0);
  float keep = ${FAR_RIPPLE} + ${1 - FAR_RIPPLE} * ripple;
  float depth = ocean ? ${OCEAN_DEPTH}.0 : ${DEPTH_RANGE}.0 * fsInput.metadata.depth * fsInput.metadata.depth;
  float flatPath = clamp(max(depth, W_MIN_THICKNESS) / max(-v.z, ${MIN_DOWN}), W_MIN_THICKNESS, ${MAX_PATH}.0);
  float l = flatPath, trust = 1.0;
  if (!ocean) {
    // The viewer fogs by the scene depth behind the surface: the length of the view ray from the surface point to what the opaque pass drew
    // there. Where nothing was drawn (the sky) the flat-bed length above stays.
    float zr = czm_unpackDepth(texture(czm_globeDepthTexture, gl_FragCoord.xy / czm_viewport.zw));
    if (zr < 0.9999999) {
      float zBehind = exp2(zr * czm_log2FarDepthFromNearPlusOne) - 1.0 + czm_currentFrustum.x;
      l = clamp(dist * max(zBehind / max(-pe.z, 1.0e-3) - 1.0, 0.0), W_MIN_THICKNESS, ${MAX_PATH}.0);
      trust = (1.0 - smoothstep(${TRUST_LENGTH[0]}, ${TRUST_LENGTH[1]}, abs(l - flatPath) / max(flatPath, ${TRUST_MIN_FLAT})))
        * (1.0 - smoothstep(${TRUST_LATERAL[0]}, ${TRUST_LATERAL[1]}, l * length(v.xy)));
    }
  }
  float inScatter = pow(min(kd / (kd + ks) * (1.0 - pow(0.98, (kd + ks) * l)), 1.0), 1.0 / 1.7);
  float transmittance = pow(0.98, l * kd);
  vec3 w1 = w_wave(p.xy, 0, u_wLayer0, vec2(${LAYERS[0][0]}, ${LAYERS[0][1]}));
  vec3 w2 = w_wave(p.xy, 1, u_wLayer1, vec2(${LAYERS[1][0]}, ${LAYERS[1][1]}));
  vec3 w3 = w_wave(p.xy, 2, u_wLayer2, vec2(${LAYERS[2][0]}, ${LAYERS[2][1]}));
  if (ocean) { w1 = normalize(vec3(w1.xy * keep, w1.z)); w2 = normalize(vec3(w2.xy * keep, w2.z)); w3 = normalize(vec3(w3.xy * keep, w3.z)); }
  vec3 wavef = (w1 + w2 * 0.4 + w3 * 0.6) * 0.5;
  float g1 = w_reflectAt(look, dot(v, w1)), g2 = w_reflectAt(look, dot(v, (w2 + w3) * 0.5)), g3 = w_reflectAt(look, dot(v, w3));
  float k = min(1.0, g1 * g1 + g2 * g2 + g3 * g3), dy = w_reflectAt(look, dot(v, wavef));
  vec3 n = normalize(vec3(wavef.x * t2.a, wavef.y * t3.a, wavef.z));
  vec3 shown = w_skyOf(reflect(v, n));
  vec3 radiance = vec3(w_s2l(w_toneInverse(voidLook, shown.r)), w_s2l(w_toneInverse(voidLook, shown.g)), w_s2l(w_toneInverse(voidLook, shown.b)));
  float vdu = clamp(-2.0 * v.z, 0.0, 1.0);
  vec3 glintNormal = normalize(normalize(wavef) + vec3(0.0, 0.0, 1.0) * (max(dist, 32.0) / 32.0 * (1.0 - vdu)));
  vec3 glint = w_punctual(glintNormal, -v, t1.xyz, t2.rgb, t1.w) * t3.rgb * clamp(fsInput.metadata.lit, 0.0, 1.0);
  vec3 extra = fogLinear * (inScatter * (1.0 - k)) + radiance * (k * dy) + glint;
  float through = transmittance * (1.0 - k);
  vec3 b0 = ocean ? vec3(0.0) : mix(vec3(${BED_REFERENCE}), fsInput.metadata.bed, trust);
  vec3 target = vec3(w_displayed(look, through, b0.r, extra.r), w_displayed(look, through, b0.g, extra.g), w_displayed(look, through, b0.b, extra.b));
  float slope = clamp((w_slope(look, through, b0.r, extra.r) + w_slope(look, through, b0.g, extra.g) + w_slope(look, through, b0.b, extra.b)) / 3.0, 0.0, 1.0);
  float alpha = 1.0 - slope;
  vec3 color = alpha < ${MIN_ALPHA} ? target : clamp((target - slope * b0) / alpha, 0.0, 1.0);
  if (ocean) { color = target; alpha = 1.0; } // opaque: the surface is the target itself
  if (u_wMode > 1.5) { color = vec3(alpha, depth / 64.0, fsInput.metadata.lit); alpha = 1.0; } // diagnostic: alpha, depth, lit
  material.diffuse = vec3(w_s2l(color.r), w_s2l(color.g), w_s2l(color.b));
  material.alpha = alpha;
}
`;

/**
 * The page's water: `load(normalMapName)` with the index's water normal map (null: none, the baked water stays), `setEnabled(on)` (true,
 * false, or 'terms' for tests: alpha, depth and lit share as red, green and blue), `state()`. It follows the aerial controller's look file
 * (`aerial.parsed()`); a schema 2 file has no water values, and the baked water stays. `apply(tileset)` gives a tileset the shader.
 */
export function createWater(Cesium, scene, {aerial, tileset}) {
  const camera = scene.camera;
  let enabled = true, mode = 1, normalName = null, parsed = null, shader = null, windowOrigin = null;
  const worldToGrid = new Cesium.Matrix4(), eyeToGrid = new Cesium.Matrix4(), t3 = new Cesium.Cartesian3(), mat = new Cesium.Matrix3();
  const floatTexture = (width, height, data) => new Cesium.TextureUniform({typedArray: data, width, height, pixelFormat: Cesium.PixelFormat.RGBA,
    pixelDatatype: Cesium.PixelDatatype.FLOAT, minificationFilter: Cesium.TextureMinificationFilter.NEAREST,
    magnificationFilter: Cesium.TextureMagnificationFilter.NEAREST});
  const byteTexture = (width, height, data, linear = false) => new Cesium.TextureUniform({typedArray: data, width, height,
    pixelFormat: Cesium.PixelFormat.RGBA, pixelDatatype: Cesium.PixelDatatype.UNSIGNED_BYTE,
    minificationFilter: linear ? Cesium.TextureMinificationFilter.LINEAR : Cesium.TextureMinificationFilter.NEAREST,
    magnificationFilter: linear ? Cesium.TextureMagnificationFilter.LINEAR : Cesium.TextureMagnificationFilter.NEAREST});

  function build() {
    const U = Cesium.UniformType;
    const looks = lookTable(parsed), water = waterTable(parsed);
    windowOrigin = null;
    return new Cesium.CustomShader({
      uniforms: {
        u_wMode: {type: U.FLOAT, value: mode},
        u_wEyeToGrid: {type: U.MAT3, value: new Cesium.Matrix3()},
        u_wCamLocal: {type: U.VEC3, value: new Cesium.Cartesian3()},
        u_wCamRegion: {type: U.VEC2, value: new Cesium.Cartesian2()},
        u_wWindow: {type: U.VEC2, value: new Cesium.Cartesian2()},
        u_wVoid: {type: U.FLOAT, value: parsed.void},
        u_wPhase: {type: U.VEC2, value: new Cesium.Cartesian2()},
        u_wLayer0: {type: U.VEC2, value: new Cesium.Cartesian2()},
        u_wLayer1: {type: U.VEC2, value: new Cesium.Cartesian2()},
        u_wLayer2: {type: U.VEC2, value: new Cesium.Cartesian2()},
        u_wLookTex: {type: U.SAMPLER_2D, value: floatTexture(looks.width, looks.height, looks.data)},
        u_wWaterTex: {type: U.SAMPLER_2D, value: floatTexture(water.width, water.height, water.data)},
        u_wRegionTex: {type: U.SAMPLER_2D, value: floatTexture(1, 1, new Float32Array([parsed.void, 0, -2, 0]))},
        u_wCellTex: {type: U.SAMPLER_2D, value: byteTexture(1, 1, new Uint8Array(4))},
        u_wSkyTex: {type: U.SAMPLER_2D, value: byteTexture(SKY_COLUMNS, SKY_ROWS, skyTable(parsed), true)},
        u_wNormal: {type: U.SAMPLER_2D, value: new Cesium.TextureUniform({url: `/3d/${normalName}`, repeat: true,
          minificationFilter: Cesium.TextureMinificationFilter.LINEAR_MIPMAP_LINEAR, magnificationFilter: Cesium.TextureMagnificationFilter.LINEAR})},
      },
      fragmentShaderText: FRAGMENT_SHADER,
    });
  }

  function attach() {
    const set = tileset();
    if (!set) return;
    const wanted = enabled && shader ? shader : undefined;
    if (set.customShader !== wanted) set.customShader = wanted;
  }

  function update() {
    const now = aerial.parsed();
    if (now !== parsed) {
      parsed = now;
      shader = parsed?.water && normalName ? build() : null;
    }
    attach();
    if (!shader) return;
    const set = tileset();
    if (!set) return;
    Cesium.Matrix4.inverseTransformation(set.modelMatrix, worldToGrid);
    Cesium.Matrix4.multiply(worldToGrid, camera.inverseViewMatrix, eyeToGrid);
    Cesium.Matrix4.getMatrix3(eyeToGrid, mat);
    Cesium.Matrix4.getTranslation(eyeToGrid, t3);
    const rx = Math.floor(t3.x / 256), ry = Math.floor(t3.y / 256);
    shader.setUniform('u_wEyeToGrid', Cesium.Matrix3.clone(mat));
    shader.setUniform('u_wCamLocal', new Cesium.Cartesian3(t3.x - rx * 256, t3.y - ry * 256, t3.z));
    shader.setUniform('u_wCamRegion', new Cesium.Cartesian2(rx, ry));
    const phases = wavePhases(rx, ry);
    shader.setUniform('u_wPhase', new Cesium.Cartesian2(...phases.warp));
    phases.layers.forEach((phase, i) => shader.setUniform(`u_wLayer${i}`, new Cesium.Cartesian2(...phase)));
    // The region window follows the camera's region: rebuilt when it leaves the window's middle half.
    if (!windowOrigin || Math.abs(rx - windowOrigin[0] - WINDOW / 2) > WINDOW / 4 || Math.abs(ry - windowOrigin[1] - WINDOW / 2) > WINDOW / 4) {
      windowOrigin = [rx - WINDOW / 2, ry - WINDOW / 2];
      const w = regionWindow(parsed, windowOrigin);
      shader.setUniform('u_wRegionTex', floatTexture(WINDOW, WINDOW, w.table));
      shader.setUniform('u_wCellTex', byteTexture(w.atlasSide, w.atlasSide, w.atlas));
      shader.setUniform('u_wWindow', new Cesium.Cartesian2(...windowOrigin));
    }
  }
  scene.preRender.addEventListener(update);

  return {
    load(name) {
      if (name === normalName) return;
      normalName = name;
      parsed = null; // rebuilt at the next frame
      shader = null;
      attach();
      scene.requestRender();
    },
    setEnabled(on) {
      enabled = Boolean(on);
      mode = on === 'terms' ? 2 : 1;
      if (shader) shader.setUniform('u_wMode', mode);
      attach();
      scene.requestRender();
    },
    state: () => ({normalMap: normalName, on: Boolean(enabled && shader), mode: mode === 2 ? 'terms' : null, values: Boolean(parsed?.water)}),
  };
}
