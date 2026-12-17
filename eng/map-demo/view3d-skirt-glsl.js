// The skirt material's shaders (ADR 0075), GLSL ES 3.00 for the three.js page: view3d-skirt.js line for line. Constants come from that
// module, so the numbers cannot drift; the text of the arithmetic follows the JS functions of the same names, and eng/test-demo-browser.mjs --only-3d
// compares drawn skirt pixels with the JS reference. Engine-free: only strings, so Node tests can read them. view3d-tiles.js builds the material.
//
// The skirt primitive's attributes (docs/map-demo.md): `position`, `uv` (the drape coordinate of the edge point, the same at the top and the bottom of
// a column) and `_anaxskirt` (the depth in metres below the column's top; three's glTF loader lower-cases the name). `map` is the tile's drape
// (the terrain's own picture), `u_gridOffset` the engine origin modulo PERIOD (so a world position plus it is a grid position modulo PERIOD, the
// strata being periodic), `u_strata` 1 for the strata and 0 for the plain colour and gradient.
import {BAND_EDGE, DARKEN_DEPTH, DEEPEST_SHARE, GRAIN, LAYERS, MIP_BIAS, MIP_CAP, PERIOD, WARP_SHARE, WARP_SPAN} from './view3d-skirt.js';

const f = value => Number.isInteger(value) ? `${value}.0` : String(value);

export const VERTEX_SHADER = `
precision highp float;
uniform mat4 modelMatrix;
uniform mat4 modelViewMatrix;
uniform mat4 projectionMatrix;
in vec3 position;
in vec2 uv;
in float _anaxskirt;
out vec2 vUv;
out float vDepth;
out vec3 vWorld;
void main() {
  vUv = uv;
  vDepth = _anaxskirt;
  vWorld = (modelMatrix * vec4(position, 1.0)).xyz;
  gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
}`;

export const FRAGMENT_SHADER = `
precision highp float;
precision highp int;
precision highp sampler2D;
uniform sampler2D map;
uniform vec2 u_gridOffset;
uniform float u_strata;
uniform vec4 u_clip;
uniform vec4 u_clipUnder;
in vec2 vUv;
in float vDepth;
in vec3 vWorld;
out vec4 fragColor;

const float TAU = 6.283185307179586;
const float PERIOD = ${f(PERIOD)};
const float DARKEN_DEPTH = ${f(DARKEN_DEPTH)};
const float DEEPEST_SHARE = ${f(DEEPEST_SHARE)};
const float MIP_BIAS = ${f(MIP_BIAS)};
const float MIP_CAP = ${f(MIP_CAP)};
const float BAND_EDGE = ${f(BAND_EDGE)};
const float WARP_SHARE = ${f(WARP_SHARE)};
const float WARP_SPAN = ${f(WARP_SPAN)};

float smooth01(float t) { return t * t * (3.0 - 2.0 * t); }

// hash(i, salt) of view3d-skirt.js: integer arithmetic on uints, which wrap modulo 2^32 as Math.imul does.
float hash1(int i, int salt) {
  uint h = uint(i) * 0x27d4eb2du ^ uint(salt) * 0x165667b1u;
  h ^= h >> 15u; h *= 0x85ebca6bu;
  h ^= h >> 13u; h *= 0xc2b2ae35u;
  h ^= h >> 16u;
  return float(h >> 8u) / 16777216.0;
}

float noise1(float t, int salt) {
  float i = floor(t), f = t - i;
  float a = hash1(int(i), salt), b = hash1(int(i) + 1, salt);
  return 2.0 * (a + (b - a) * smooth01(f)) - 1.0;
}

float band1(float t, int salt) {
  float i = floor(t), f = t - i;
  float s = smooth01(clamp((f - (1.0 - BAND_EDGE)) / BAND_EDGE, 0.0, 1.0));
  float a = hash1(int(i), salt), b = hash1(int(i) + 1, salt);
  return 2.0 * (a + (b - a) * s) - 1.0;
}

float wave(float a, float b, float phase, vec2 xy) { return sin((a * xy.x + b * xy.y) * (TAU / PERIOD) + phase); }

float layerPosition(float h, float thickness, int salt) { return h / thickness + WARP_SHARE * noise1(h / (thickness * WARP_SPAN), salt + 16); }

// strata(x, y, z): the lightness multiplier at a grid position (x and y modulo PERIOD).
float strata(vec2 xy, float z) {
  float w1 = 0.9 * wave(8.0, 3.0, 1.3, xy) + 0.45 * wave(24.0, -17.0, 4.1, xy) + 0.2 * wave(40.0, 29.0, 0.7, xy);
  float w2 = 0.7 * wave(5.0, -7.0, 2.2, xy) + 0.35 * wave(19.0, 23.0, 5.5, xy) + 0.15 * wave(53.0, -31.0, 3.3, xy);
  float fields[3] = float[3](w1, 0.5 * (w1 + w2), w2);
  float light = 0.0;
${LAYERS.map(({thickness, amplitude, salt, field}) =>
    `  light += ${f(amplitude)} * band1(layerPosition(z + fields[${field}], ${f(thickness)}, ${salt}), ${salt});`).join('\n')}
${GRAIN.map(({scale, offset, amplitude, salt, field}) =>
    `  light += ${f(amplitude)} * noise1((z + fields[${field}]) * ${f(scale)} + ${f(offset)}, ${salt});`).join('\n')}
  return 1.0 + light;
}

void main() {
  // The mip the screen would pick for the drape (floored at 0), plus MIP_BIAS, capped: mipLevel() of view3d-skirt.js.
  vec2 texels = vUv * vec2(textureSize(map, 0));
  vec2 dx = dFdx(texels), dy = dFdy(texels);
  float natural = 0.5 * log2(max(max(dot(dx, dx), dot(dy, dy)), 1.0));
  vec3 edge = textureLod(map, vUv, min(natural + MIP_BIAS, MIP_CAP)).rgb;
  // shade() and strata(): the gradient is in display values, and so is the multiplier.
  float shade = 1.0 - (1.0 - DEEPEST_SHARE) * clamp(vDepth, 0.0, DARKEN_DEPTH) / DARKEN_DEPTH;
  vec2 grid = vWorld.xy + u_gridOffset;
  grid -= PERIOD * floor(grid / PERIOD);
  float k = shade * (u_strata > 0.5 ? strata(grid, vWorld.z) : 1.0);
  fragColor = vec4(clamp(edge * k, 0.0, 1.0), 1.0);
  // A per-plane pass (view3d-planes.js) keeps one side of a plane: u_clip is the renderer's clipping plane (its normal and constant, in the engine's
  // world; what lies where its distance is negative goes), or all zero for none (a vertical pane's plane too). The built-in materials are
  // clipped by the renderer's clipping planes; this raw shader clips itself, after the derivatives.
  // u_clipUnder is a second such plane (a pane's mirror keeps what lies above the drawn ocean), or all zero.
  if (dot(u_clip.xyz, vWorld) + u_clip.w < 0.0 || dot(u_clipUnder.xyz, vWorld) + u_clipUnder.w < 0.0) discard;
}`;
