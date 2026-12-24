// The water pass's shaders (ADR 0076), GLSL ES 3.00 for the three.js page: `march`, `refractedRay`, `leaveWater`, `followWater`, `shadeOverScene`
// and `waterPath` of view3d-water.js, line for line, which the golden vectors of WaterView pin; eng/test-demo-browser.mjs --only-3d compares drawn pixels with them. The helpers
// (look, tone table, reflectance table, sky, glitter, waves) are the Cesium-era page's (ADR 0068, recovered from git at 2313722e) with its engine names
// replaced. Engine-free: only strings, so Node tests can read them. view3d-water-pass.js builds the materials.
//
// Inputs. `sceneColor` and `sceneDepth` are the opaque pass's colour and depth (target A); the pass draws over a copy of that colour (target B) and does its
// own depth test against A, so no water fragment shows where the opaque pass drew something in front of it. The view ray is bent at the surface or pane
// (Snell's law) and marched through A's depth to its first true hit, so what is behind, the path in the water and its fog belong to one ray. Grid positions are relative to the camera's
// region (`u_camRegion`, an absolute region index) as in the haze pass, so single precision holds; the eye-to-grid rotation is built in doubles every frame.
// The region window, look table and sky table are the haze pass's own textures. `u_propTex` is a surface's depth codes and `u_shareTex` its shares (the
// surface's lit share, the bed's sun share), each read through its mask (ADR 0094); a pane (`PANE` defined) reads its water's for the bed.
// With CAUSTICS defined (the bed caustics' tier: 1 every layer's photon pattern, 2 the finest layer's, 3 the procedural lines) `u_normal` is
// a texture array: layer 0 the normal map, then each wave layer's pattern brackets (causticPatterns of view3d-caustics.js), so the shader keeps its
// sampler count. Without it the shader is the one before the bed caustics.
import {ATLAS_SIDE, CELLS, MAX_COLUMNS, SKY_COLUMNS, SKY_ROWS, SPLIT_BUDGET, SPLIT_PIECES, WINDOW} from './view3d-aerial.js';
import {DEPTH_TOLERANCE_GLSL} from './view3d-logic.js';
import {COAST_METRES, OCEAN_BEND_FAR, OCEAN_BEND_NEAR, OCCUPANCY_SIDE} from './view3d-ocean.js';
import {MIRROR_REACH, MIRROR_WAVE, PANE_SLOTS} from './view3d-reflect.js';
import {LEVEL_STEP, LOOK_METRES, MIRROR_DEPTH, SHELF_EASE, SHELF_METRES, SHELF_SLOPE} from './view3d-shelf.js';
import {CAUSTIC_BIAS, CAUSTIC_BIAS_FEET, CAUSTIC_BRACKETS, CAUSTIC_SLICES, CAUSTIC_SPREAD, FINEST, PROCEDURAL, PROCEDURAL_MEAN, PROCEDURAL_RAMP, PROCEDURAL_WAVELENGTHS,
  causticArrayLayer} from './view3d-caustics.js';
import {BED_MAX_PATH, BED_MOST_STEPS, BED_REFINE, BED_STEPS, DEPTH_RANGE, EDGE_FADE, EXIT_FADE, FAR_RIPPLE, FIELD_CELLS, FIELD_COARSE, FIELD_NORMAL_REACH, FIELD_PLANE_TOLERANCE, DOUBT_STEPS, SIDE_AMBIENT, GLINT_LEVELS, GLINT_SLOPE, IOR, OCEAN_DEPTH, OCEAN_REFINE, LAYERS, MARCH_REACH, MARCH_STEPS, MARCH_THICKNESS, MARCH_THICKNESS_SHARE, MAX_PATH, MENISCUS, MENISCUS_PIXELS,
  MENISCUS_WIDTH, MIN_FORWARD, MIN_THICKNESS, PANE_GLINT, PANE_REFLECT_CAP, PANE_STEP, PLANE_TOLERANCE, PLANE_TOLERANCE_SHARE, REFINE_STEPS, REFRACT_SLOPE, WALK_COLUMNS,
  UNKNOWN_CODE, UNKNOWN_DEPTH, WARP, SIDE_SEEN_TEXELS, SIDE_SEEN_SLANT} from './view3d-water.js';

const f = value => Number.isInteger(value) ? `${value}.0` : String(value);

// The look, tone and region lookups of a grid position, shared by the water shader and the structure materials' caustic gain (ADR 0087;
// view3d-structure-caustics.js): the water shader's text, moved here unchanged. Needs NODEPTH and the region, cell, look and water uniforms.
export const LOOK_GLSL = `// The region texel of the column at offset cell from the camera's region (look, water height, atlas slot or -1, -2 none, -3 the ocean's void; floor).
vec4 columnAt(vec2 cell) {
  vec2 reg = u_camRegion + cell - u_window;
  if (reg.x < 0.0 || reg.y < 0.0 || reg.x > ${WINDOW - 1}.0 || reg.y > ${WINDOW - 1}.0) return vec4(u_void, u_voidCol.y, u_voidCol.x, u_voidCol.z);
  return texelFetch(u_regionTex, ivec2(reg), 0);
}
// The height the water stands at in a column: a region's, the ocean's in the void, or none.
float waterOf(vec4 r) { return r.z > -1.5 || r.z < -2.5 ? r.y : -NODEPTH; }
float w_s2l(float c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float w_l2s(float c) { return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
int w_lookAt(vec3 p) {
  vec2 off = floor(p.xy / 256.0);
  vec2 local = p.xy - off * 256.0;
  vec4 r = columnAt(off);
  if (r.z < 0.0) return int(r.x + 0.5);
  int slot = int(r.z + 0.5);
  ivec2 c = ivec2(clamp(floor(local / 4.0), 0.0, ${CELLS - 1}.0));
  vec4 v = texelFetch(u_cellTex, ivec2((slot % ${ATLAS_SIDE}) * ${CELLS} + c.x, (slot / ${ATLAS_SIDE}) * ${CELLS} + c.y), 0);
  return int(v.r * 255.0 + 0.5) + 256 * int(v.g * 255.0 + 0.5);
}
float w_toneOf(int look, int k) { return texelFetch(u_lookTex, ivec2(11 + k / 4, look), 0)[k - (k / 4) * 4]; }
float w_toneForward(int look, float e) {
  float x = clamp(e, 0.0, 1.0) * 16.0;
  int k = min(int(floor(x)), 15);
  float a = w_toneOf(look, k), b = w_toneOf(look, k + 1);
  return a + (b - a) * (x - float(k));
}
// toneInverse of view3d-aerial.js: the first knot interval whose upper end d does not pass, found by bisection (the tone table is non-decreasing, so it is the
// linear search's interval, with a third of the texture reads).
float w_toneInverse(int look, float d) {
  if (d <= w_toneOf(look, 0)) return 0.0;
  if (d > w_toneOf(look, 16)) return 1.0;
  int lo = 0, hi = 16;
  for (int i = 0; i < 4; i++) {
    int mid = (lo + hi) / 2;
    if (d <= w_toneOf(look, mid)) hi = mid; else lo = mid;
  }
  float a = w_toneOf(look, lo), span = w_toneOf(look, hi) - a;
  return (float(lo) + (span > 0.0 ? (d - a) / span : 0.0)) / 16.0;
}
vec4 w_water(int look, int t) { return texelFetch(u_waterTex, ivec2(t, look), 0); }
`;

// A colour displayed through look `look` after the light through it is scaled by `through` (and `e` added), in linear light.
export const DISPLAY_GLSL = `float w_displayed(int look, float through, float behind, float e) {
  float linear = through * w_s2l(w_toneInverse(look, clamp(behind, 0.0, 1.0))) + e;
  return w_toneForward(look, w_l2s(clamp(linear, 0.0, 1.0)));
}
`;

// The caustic gain of a point under the water (ADR 0087): causticBias, layerGain, proceduralGain and causticGain of view3d-caustics.js. Needs
// the CAUSTICS define, u_normal as the texture array, the caustic and wave-phase uniforms and IOR.
export const CAUSTIC_GAIN_GLSL = `#ifdef CAUSTICS
// CausticBias, layerGain, proceduralGain and causticGain of view3d-caustics.js. The level-of-detail bias at a footprint (m).
float w_causticBias(float foot) {
  return mix(${f(CAUSTIC_BIAS[0])}, ${f(CAUSTIC_BIAS[1])}, clamp(log2(max(foot, 1.0e-6) / ${f(CAUSTIC_BIAS_FEET[0])}) / ${f(Math.log2(CAUSTIC_BIAS_FEET[1] / CAUSTIC_BIAS_FEET[0]))}, 0.0, 1.0));
}
#if CAUSTICS < 3
const float W_SLICES[${CAUSTIC_SLICES.length}] = float[${CAUSTIC_SLICES.length}](${CAUSTIC_SLICES.map(f).join(', ')});
// Wave layer i's gain at its texture coordinate uv, the texture rate (texels a metre), the effective depth de and the footprint, with its uniforms'
// components: the bracket about de (array layer causticArrayLayer(i, j)) read no finer than the footprint and the finer layers' deflection blur, its
// two slices blended with their contrast kept, washed by the coarser layers.
float w_causticLayer(int i, vec2 uv, float rate, float de, float foot, float code, float focal, float spread, float wash) {
  float s = de * focal;
  int j = 0;
  for (int q = 1; q < ${CAUSTIC_BRACKETS}; q++) if (s > W_SLICES[q]) j = q;
  float lod = max(log2(max(foot * rate, 1.0e-9)) + w_causticBias(foot), log2(max(de * spread * rate, 1.0e-9)));
  vec4 c = textureLod(u_normal, vec3(uv, float(${causticArrayLayer(0, 0)} + i * ${CAUSTIC_BRACKETS} + j)), lod);
  float k0 = (c.r * 65280.0 + c.g * 255.0) / code, k1 = (c.b * 65280.0 + c.a * 255.0) / code, k;
  if (s <= W_SLICES[0]) k = 1.0 + (k0 - 1.0) * s / W_SLICES[0];
  else if (s >= W_SLICES[${CAUSTIC_SLICES.length - 1}]) k = k1;
  else {
    float t = (s - W_SLICES[j]) / (W_SLICES[j + 1] - W_SLICES[j]);
    vec3 b = u_causticBlend[i * ${CAUSTIC_BRACKETS} + j];
    float blended = (1.0 - t) * (1.0 - t) * b.x + t * t * b.y + 2.0 * t * (1.0 - t) * b.z, target = (1.0 - t) * b.x + t * b.y;
    k = k0 + (k1 - k0) * t;
    if (blended > 0.0) k = 1.0 + (k - 1.0) * sqrt(target / blended);
  }
  return max(1.0 + (k - 1.0) * inversesqrt(1.0 + de * de * wash), 0.0);
}
#else
// The procedural tier: a layer's ridge octave (its deviation from 1) at its texture coordinate uv.
float w_procedural(vec2 uv, float de, float foot, float focal, float spread, float wash, float wavelength) {
  vec2 p = 6.283185307179586 * fract(uv);
  float a = dot(vec2(${f(PROCEDURAL.a[0])}, ${f(PROCEDURAL.a[1])}), p), b = dot(vec2(${f(PROCEDURAL.b[0])}, ${f(PROCEDURAL.b[1])}), p);
  float q = (cos(a) + cos(b) + cos(a + b) + 1.0) / ${f(PROCEDURAL.width)};
  float blur = max(foot, de * spread / ${f(CAUSTIC_SPREAD)}), r = blur / ${f(PROCEDURAL.fade)} / wavelength;
  float contrast = ${f(PROCEDURAL.gain)} * min(de * focal / ${f(PROCEDURAL_RAMP)}, 1.0) * inversesqrt(1.0 + de * de * wash) / (1.0 + r * r);
  return max(1.0 + contrast * (exp(-q * q) - ${f(PROCEDURAL_MEAN)}), 0.0) - 1.0;
}
#endif
// The caustic gain k (unfaded) at the bed point bed (camera-region-local) depth metres under its water's top, the light body at the unit direction
// sun, the look's lean, a pixel's footprint on the bed foot (m); sunPath the sun's path in the water. 1 where no direct light reaches (no depth, the
// light body under the horizon, or no patterns). The fade and the sun share are the caller's.
float w_causticGain(vec2 bed, float depth, vec3 sun, vec2 lean, float foot, out float sunPath) {
  sunPath = 0.0;
  if (!(depth > 0.0) || !(sun.z > 0.01) || !(u_causticTrace.x > 0.0)) return 1.0;
  float eta = 1.0 / IOR, ci = sun.z, si2 = max(1.0 - ci * ci, 0.0), cr = sqrt(1.0 - eta * eta * si2);
  sunPath = depth / cr;
  vec2 xs = bed + eta * sun.xy * (depth / cr);
  float g0 = (cr - eta * ci) / cr, g1 = eta * (eta - eta * eta * ci / cr) / (cr * cr);
  // The effective depth: the depth scaled to the traced look's refraction and lean.
  float de = depth * max(abs(g0), abs(g0 + g1 * si2)) * max(abs(lean.x), abs(lean.y)) / u_causticTrace.x;
  float a = 1.0 - ${f(WARP[0] * WARP[2])} * sin(u_phase.x + ${WARP[0]} * xs.x);
  float wx = xs.x + (cos(u_phase.x + ${WARP[0]} * xs.x) + sin(u_phase.y + ${WARP[1]} * xs.y)) * ${f(WARP[2])};
  vec2 uv0 = u_layer0 + vec2(wx * ${f(LAYERS[0][0])}, xs.y * ${f(LAYERS[0][1])}), uv1 = u_layer1 + vec2(wx * ${f(LAYERS[1][0])}, xs.y * ${f(LAYERS[1][1])}),
    uv2 = u_layer2 + vec2(wx * ${f(LAYERS[2][0])}, xs.y * ${f(LAYERS[2][1])});
#if CAUSTICS == 3
  return max(1.0 + w_procedural(uv0, de, foot, u_causticFocal.x, u_causticSpread.x, u_causticWash.x, ${f(PROCEDURAL_WAVELENGTHS[0])})
    + w_procedural(uv1, de, foot, u_causticFocal.y, u_causticSpread.y, u_causticWash.y, ${f(PROCEDURAL_WAVELENGTHS[1])})
    + w_procedural(uv2, de, foot, u_causticFocal.z, u_causticSpread.z, u_causticWash.z, ${f(PROCEDURAL_WAVELENGTHS[2])}), 0.0);
#elif CAUSTICS == 2
  return w_causticLayer(${FINEST}, uv${FINEST}, max(${f(LAYERS[FINEST][0])} * a, ${f(LAYERS[FINEST][1])}) * u_causticTrace.y, de, foot, u_causticCode.${'xyz'[FINEST]},
    u_causticFocal.${'xyz'[FINEST]}, u_causticSpread.${'xyz'[FINEST]}, u_causticWash.${'xyz'[FINEST]});
#else
  float k = 1.0;
${LAYERS.map((sc, i) => `  k *= w_causticLayer(${i}, uv${i}, max(${f(sc[0])} * a, ${f(sc[1])}) * u_causticTrace.y, de, foot, u_causticCode.${'xyz'[i]}, u_causticFocal.${'xyz'[i]},
    u_causticSpread.${'xyz'[i]}, u_causticWash.${'xyz'[i]});`).join('\n')}
  return k;
#endif
}
#endif
`;

export const VERTEX_SHADER = `
precision highp float;
uniform mat4 modelViewMatrix;
uniform mat4 projectionMatrix;
in vec3 position;
in vec2 uv;
out vec3 vEye;
out vec2 vUv;
void main() {
  vec4 eye = modelViewMatrix * vec4(position, 1.0);
  vEye = eye.xyz;
  vUv = uv;
  gl_Position = projectionMatrix * eye;
}`;

/**
 * The vertex shader of the page's ocean (ADR 0076): a full-screen quad. The fragment shader intersects each pixel's ray with the ocean's
 * plane itself, so the quad's own depth is not used (the fragment writes `gl_FragDepth`).
 */
export const OCEAN_VERTEX_SHADER = `
precision highp float;
in vec3 position;
out vec2 vNdc;
void main() {
  vNdc = position.xy;
  gl_Position = vec4(position.xy, 0.0, 1.0);
}`;

/**
 * The fragment shader of a water surface (`false` or 'surface'), of a side pane (`true` or 'pane'), of the page's ocean drawn over the scene in the
 * water pass ('ocean') or of the ocean drawn flat into the opaque pass when the water pass is off ('flat'): the water's deep colour, no
 * waves and no read of the scene, which the opaque pass is drawing into.
 */
export function fragmentShader(kind) {
  // The fog over the path lw at the look's terms t0 and t1.
  const FOG = `  vec3 fogLinear = vec3(w_s2l(t0.r), w_s2l(t0.g), w_s2l(t0.b));
  float kd = t0.a, ks = 1.0 / max(t1.x, 0.3);
  float inScatter = pow(min(kd / (kd + ks) * (1.0 - pow(0.98, (kd + ks) * lw)), 1.0), 1.0 / 1.7);
  float transmittance = pow(0.98, lw * kd);
`;
  const pane = kind === true || kind === 'pane', ocean = kind === 'ocean' || kind === 'flat', flat = kind === 'flat';
  return `
precision highp float;
precision highp int;
precision highp sampler2D;
${pane ? '#define PANE 1' : ''}
${ocean ? '#define OCEAN 1' : ''}
${flat ? '#define FLAT 1' : ''}
${flat ? '' : `uniform sampler2D sceneColor;
uniform sampler2D sceneDepth;`}
${ocean && !flat ? `uniform sampler2D refrColor; // the refraction source (view3d-planes.js): the opaque scene clipped at the ocean's plane, or A where it has none
uniform sampler2D refrDepth;
uniform float u_refrOn;      // the share of the bend the plane's clipped source gets (0..1: eased in and out as it gains or loses one; 0: none)` : ''}
${!ocean ? `// A region's water reads A in the water too (its structures come from the structure field, not a clipped source's march), which keeps
// the shader's samplers within WebGL's 16.
#define refrColor sceneColor
#define refrDepth sceneDepth
// The structure field of this water's plane (view3d-field.js), up to two solids a texel (ADR 0076 amended 2026-12-22): each one's colour seen
// from above (its alpha says how far it is doubted: stands), the second's picture north of the first's, and their heights under the plane.
uniform sampler2D u_fieldTop;
uniform sampler2D u_fieldColumns; // the first solid's top and bottom (red, green), then the second's under it (blue, alpha; top under bottom: none)
uniform sampler2D u_fieldCoarse; // per FIELD_COARSE x FIELD_COARSE texels, the highest top and lowest bottom of the first solids, then of the second
uniform vec4 u_field;      // the fine square's south-west corner (camera-region-local), its texel (m) and texels a side; texel 0: no field
uniform vec4 u_fieldFar;   // the coarse square's, beside it in the textures (texel 0: none)
uniform vec4 u_fieldLo;    // the submerged structures' bounds: west, south (camera-region-local), lowest (grid); the plane's height
uniform vec3 u_fieldHi;    // east, north, highest` : ''}
uniform sampler2D u_lookTex;
uniform sampler2D u_waterTex;
uniform sampler2D u_regionTex;
uniform sampler2D u_cellTex;
uniform sampler2D u_skyTex;
#ifdef CAUSTICS
precision highp sampler2DArray;
uniform sampler2DArray u_normal;
#define W_NORMAL(uv) texture(u_normal, vec3(uv, 0.0))
#define W_NORMAL_GRAD(uv, dx, dy) textureGrad(u_normal, vec3(uv, 0.0), dx, dy)
// Caustics (causticUniforms of view3d-caustics.js), per wave layer: the code of a gain of 1, its focal depth's inverse, its deflection blur per metre
// of effective depth and its wash; each bracket's two slices' variances and covariance; the traced look's gMax leanMax and the patterns' size.
uniform vec3 u_causticCode;
uniform vec3 u_causticFocal;
uniform vec3 u_causticSpread;
uniform vec3 u_causticWash;
uniform vec3 u_causticBlend[${3 * CAUSTIC_BRACKETS}];
uniform vec2 u_causticTrace;
#else
uniform sampler2D u_normal;
#define W_NORMAL(uv) texture(u_normal, uv)
#define W_NORMAL_GRAD(uv, dx, dy) textureGrad(u_normal, uv, dx, dy)
#endif
${ocean ? `uniform sampler2D u_occ;       // the regions around the view: red 1 in a cell that holds a region (R8, ${OCCUPANCY_SIDE} x ${OCCUPANCY_SIDE})
uniform vec2 u_occOrigin;      // the absolute region index of the texture's texel (0, 0)
uniform float u_oceanHeight;   // the ocean's height (grid metres)
uniform float u_oceanMode;     // 0 the ocean; 1 its coast diagnostic (red the ripple strength, green the distance to the coast / ${COAST_METRES} m, blue 1 where a region is near)` : `uniform sampler2D u_propTex;   // the tile's depth codes (red)
uniform sampler2D u_shareTex;  // the picture of its lit share and its bed's sun share (ADR 0094; in a tile from before it, u_propTex's own), read through
uniform vec4 u_litMask;        // the mask of each: one channel, or the share itself on alpha, which is 1, where the tile states it for the whole tile
uniform vec4 u_sunMask;
uniform sampler2D u_bedTex;    // the tile's drape (its bed picture: the bed's colour under the water)
uniform vec3 u_tile;           // the tile's south-west corner (camera-region-local grid metres) and side; side 0: no bed to trace (the bent ray marches the scene)
uniform float u_depthRange;    // the depth range the tile states for its depth codes (m), 0: none stated (ADR 0076 amended 2026-12-21)`}
uniform vec2 u_nearFar;   // this frame's near and far planes (m)
uniform float u_reversed; // 1 with reversed floating-point depth
uniform vec2 u_res;       // the drawing buffer's size (pixels)
uniform vec2 u_tan;       // tan of the half field of view, x and y
uniform mat3 u_eyeToGrid;
uniform vec3 u_camLocal;
uniform vec2 u_camRegion;
uniform vec2 u_window;
uniform float u_void;
uniform vec3 u_voidCol;   // a column with no region: (-2 nothing, or -3 the ocean's void and its water height; water height; floor)
uniform vec2 u_phase;
uniform vec2 u_layer0;
uniform vec2 u_layer1;
uniform vec2 u_layer2;
uniform float u_refract;  // REFRACTION_ON, or 0 (the unbent ray)
uniform float u_mode;     // 1 the water; 2 its terms (red the path / 64, or 1 for none; green the property depth / 64; blue the lit share); 3 the glint
                          // (red the glitter's brightest channel, linear, to 1; green the lit share; blue the lobe's widening, 1 - alpha / widened alpha);
                          // 6 the caustic (red k' / 4, green the bed's sun share f, blue the fade; (0.25, 0, 0) without a bed hit)
uniform float u_glintVar[${GLINT_LEVELS}]; // the slope variance each mip level of the normal map averages away (lostVariance of view3d-water.js)
uniform float u_glintLevels;              // the table's length (0: no widening)
uniform float u_sun;      // 1 with the sun's specular (the glitter and a pane's glint), 0 without: setWater('nosun'), the seam check's switch
uniform vec3 u_background; // the colour the opaque target is cleared to (at alpha 0: its resolved alpha is the share of a pixel the opaque pass covered)
${flat ? '' : `// With LEGS (defined while the haze pass hazes) the reflected leg is hazed as the haze pass would haze it.
uniform vec2 u_zRange;     // the haze pass's: the heights every fog box in the window lies within
uniform vec4 u_rect;       // the haze pass's: the window columns holding every fog box (empty when x0 > x1)
uniform vec4 u_legRect;    // the window columns of the listed regions (empty when x0 > x1): outside them, heading away, only the void's box is left`}
${ocean ? 'in vec2 vNdc;' : 'in vec3 vEye;\nin vec2 vUv;'}
out vec4 fragColor;
const float NODEPTH = 1.0e30;
const int WALK_COLUMNS = ${WALK_COLUMNS};
const float MIN_THICKNESS = ${f(MIN_THICKNESS)};
const float MAX_PATH = ${f(MAX_PATH)};
const float PANE_STEP = ${f(PANE_STEP)};
const float IOR = ${f(IOR)};
const int MARCH_STEPS = ${MARCH_STEPS};
const int REFINE_STEPS = ${REFINE_STEPS};
${ocean ? `const int OCEAN_REFINE = ${OCEAN_REFINE};\n` : ''}const float MARCH_REACH = ${f(MARCH_REACH)};
const float MARCH_THICKNESS = ${f(MARCH_THICKNESS)};
const float MARCH_THICKNESS_SHARE = ${f(MARCH_THICKNESS_SHARE)};
const float PLANE_TOLERANCE = ${f(PLANE_TOLERANCE)};
const float PLANE_TOLERANCE_SHARE = ${f(PLANE_TOLERANCE_SHARE)};
const float REFRACT_SLOPE = ${f(REFRACT_SLOPE)};
const float MIN_FORWARD = ${f(MIN_FORWARD)};
const float EDGE_FADE = ${f(EDGE_FADE)};
const float PANE_REFLECT_CAP = ${f(PANE_REFLECT_CAP)};
const float PANE_GLINT = ${f(PANE_GLINT)};
const float MENISCUS = ${f(MENISCUS)};
const float MENISCUS_WIDTH = ${f(MENISCUS_WIDTH)};
const float MENISCUS_PIXELS = ${f(MENISCUS_PIXELS)};
const float DEPTH_RANGE = ${f(DEPTH_RANGE)};
const float UNKNOWN_CODE = ${f(UNKNOWN_CODE)};
const float UNKNOWN_DEPTH = ${f(UNKNOWN_DEPTH)};
const int BED_STEPS = ${BED_STEPS};
const int BED_MOST_STEPS = ${BED_MOST_STEPS};
const int BED_REFINE = ${BED_REFINE};
const float BED_MAX_PATH = ${f(BED_MAX_PATH)};
const float EXIT_FADE = ${f(EXIT_FADE)};
const int FIELD_COARSE = ${FIELD_COARSE};
const int FIELD_CELLS = ${FIELD_CELLS};
const float FIELD_PLANE_TOLERANCE = ${f(FIELD_PLANE_TOLERANCE)};
const int FIELD_NORMAL_REACH = ${FIELD_NORMAL_REACH};
const int DOUBT_STEPS = ${DOUBT_STEPS};
const float SIDE_AMBIENT = ${f(SIDE_AMBIENT)};
const float SIDE_SEEN_TEXELS = ${f(SIDE_SEEN_TEXELS)};
const float SIDE_SEEN_SLANT = ${f(SIDE_SEEN_SLANT)};
const float GLINT_SLOPE = ${f(GLINT_SLOPE)};
${pane ? '// A pane bent at a face that does not face the eye is not bent: its normal is then the view\'s reverse.\n#define UNBENT (-v)' : '// A surface whose wave normal does not face the eye is bent at the flat water.\n#define UNBENT vec3(0.0, 0.0, 1.0)'}

${DEPTH_TOLERANCE_GLSL}

// The view distance of a depth sample (viewDepth in view3d-logic.js; the haze pass decodes the same way).
float depthOf(float r) {
  float n = u_nearFar.x, f = u_nearFar.y;
  if (u_reversed > 0.5) return r <= 0.0 ? NODEPTH : n * f / (r * (f - n) + n);
  if (r >= 0.9999999) return NODEPTH;
  float z = r * 2.0 - 1.0;
  return 2.0 * n * f / ((f + n) - z * (f - n));
}
${LOOK_GLSL}float w_reflectAt(int look, float cosine) {
  float x = (clamp(cosine, -1.0, 1.0) + 1.0) * 4.0;
  int k = min(int(floor(x)), 7);
  float a = w_water(look, 4 + k / 4)[k - (k / 4) * 4];
  int k1 = k + 1;
  float b = w_water(look, 4 + k1 / 4)[k1 - (k1 / 4) * 4];
  return a + (b - a) * (x - float(k));
}
vec3 w_skyOf(vec3 dir) {
  vec3 light = texelFetch(u_lookTex, ivec2(1, int(u_void + 0.5)), 0).xyz;
  float row = clamp(dir.z, -1.0, 1.0) * 8.0 + 8.0;
  float column = acos(clamp(dot(dir, light), -1.0, 1.0)) / 3.14159265 * 7.0;
  return texture(u_skyTex, vec2((column + 0.5) / ${SKY_COLUMNS}.0, (row + 0.5) / ${SKY_ROWS}.0)).rgb;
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
// glintGain and glitter of view3d-water.js: the widened lobe (alpha a1) given the light the viewer's clamped sharp lobe (alpha a0) carries, per
// channel: k is the lobe's amplitude (Fresnel times the sharp lobe's masking over 4 n.v), whose light in slope space is k; clamped at 10 a lobe whose
// peak passes the clamp keeps pi a^2 10 (2 q - 1), q = sqrt(k / (pi a^2 10)).
float w_glintLight(float k, float a) {
  float cap = 3.14159265 * a * a * 10.0;
  return k <= cap ? k : cap * (2.0 * sqrt(k / cap) - 1.0);
}
float w_glintGain(float k, float a0, float a1) {
  if (!(k > 0.0) || !(a0 > 0.0) || !(a1 > 0.0)) return 1.0;
  float target = w_glintLight(k, a0), cap = 3.14159265 * a1 * a1 * 10.0;
  float x = (target / cap + 1.0) * 0.5;
  return (target <= cap ? target : cap * x * x) / k;
}
vec3 w_glitter(vec3 normal, vec3 toEye, vec3 light, vec3 f0, float a0, float a1) {
  vec3 half_ = normalize(light + toEye);
  float nDotL = clamp(dot(normal, light), 0.001, 1.0), nDotV = clamp(abs(dot(normal, toEye)), 0.001, 1.0);
  float nDotH = clamp(dot(normal, half_), 0.0, 1.0), vDotH = clamp(dot(toEye, half_), 0.0, 1.0);
  float r90 = clamp(max(f0.r, max(f0.g, f0.b)) * 25.0, 0.0, 1.0);
  float schlick = pow(1.0 - vDotH, 5.0);
  float s2 = a0 * a0, r2 = a1 * a1;
  float g = 2.0 * nDotL / (nDotL + sqrt(s2 + (1.0 - s2) * nDotL * nDotL)) * (2.0 * nDotV / (nDotV + sqrt(s2 + (1.0 - s2) * nDotV * nDotV)));
  float f = (nDotH * r2 - nDotH) * nDotH + 1.0;
  float d = r2 / (3.14159265 * f * f);
  vec3 k = (f0 + (vec3(r90) - f0) * schlick) * (g / (4.0 * nDotV));
  return clamp(k * vec3(w_glintGain(k.r, a0, a1), w_glintGain(k.g, a0, a1), w_glintGain(k.b, a0, a1)) * d, 0.0, 10.0);
}
vec3 flatten(vec3 w, float keep) { return normalize(vec3(w.xy * keep, w.z)); }
// fresnel of view3d-water.js: the unpolarized reflectance of the air-water interface at the cosine to the normal facing the ray.
float w_fresnel(float cosine) {
  float ci = clamp(cosine, 0.0, 1.0), eta = 1.0 / IOR;
  float ct = sqrt(max(1.0 - eta * eta * (1.0 - ci * ci), 0.0));
  float rs = (ci - IOR * ct) / (ci + IOR * ct), rp = (IOR * ci - ct) / (IOR * ci + ct);
  return (rs * rs + rp * rp) * 0.5;
}
// The sky along a direction as linear light (its display step undone through the void look's tone table).
vec3 w_radiance(int voidLook, vec3 dir) {
  vec3 shown = w_skyOf(dir);
  return vec3(w_s2l(w_toneInverse(voidLook, shown.r)), w_s2l(w_toneInverse(voidLook, shown.g)), w_s2l(w_toneInverse(voidLook, shown.b)));
}
${DISPLAY_GLSL}vec3 w_wave(vec2 local, vec2 phase, vec2 s) {
  float wx = local.x + (cos(u_phase.x + ${WARP[0]} * local.x) + sin(u_phase.y + ${WARP[1]} * local.y)) * ${f(WARP[2])};
  return W_NORMAL(phase + vec2(wx * s.x, local.y * s.y)).xyz * 2.0 - 1.0;
}
// LayerLod, lostAt and glintVariance of view3d-water.js. The mip level the GPU reads a layer of scales s at (the longer screen step, in texels,
// with the warp's derivatives), the slope variance that level averages away, and wavef's share of the three layers' (their slope kept by keep).
float w_layerLod(vec2 s, vec2 jx, vec2 jy) {
  return log2(max(max(length(s * jx), length(s * jy)), 1.0e-30));
}
float w_lostAt(float lod) {
  if (u_glintLevels < 0.5) return 0.0;
  float top = u_glintLevels - 1.0, x = clamp(lod, 0.0, top);
  int k = int(min(floor(x), max(top - 1.0, 0.0)));
  return u_glintLevels < 1.5 ? u_glintVar[0] : mix(u_glintVar[k], u_glintVar[k + 1], x - float(k));
}
float w_glintVariance(vec2 local, vec2 gx, vec2 gy, float keep) {
  // The warp's Jacobian and the map's size are shared by the three layers: the screen steps in texels before each layer's scales.
  float a = 1.0 - ${f(WARP[0] * WARP[2])} * sin(u_phase.x + ${WARP[0]} * local.x), b = ${f(WARP[1] * WARP[2])} * cos(u_phase.y + ${WARP[1]} * local.y);
  float size = float(textureSize(u_normal, 0).x);
  vec2 jx = vec2(a * gx.x + b * gx.y, gx.y) * size, jy = vec2(a * gy.x + b * gy.y, gy.y) * size;
  float l1 = w_lostAt(w_layerLod(vec2(${LAYERS[0][0]}, ${LAYERS[0][1]}), jx, jy));
  float l2 = w_lostAt(w_layerLod(vec2(${LAYERS[1][0]}, ${LAYERS[1][1]}), jx, jy));
  float l3 = w_lostAt(w_layerLod(vec2(${LAYERS[2][0]}, ${LAYERS[2][1]}), jx, jy));
  return keep * keep * 0.25 * (l1 + 0.16 * l2 + 0.36 * l3);
}

// waterPath of view3d-water.js (exitKind its exit): the ray's length in the water from the fragment at start (camera-region-local), the water in the fragment's own
// column standing at top, and scene the distance from the fragment to what the opaque pass drew behind (NODEPTH for nothing). seen is true when
// the path ends at something to show: what was drawn, in the water or beyond an open face it leaves through, or the water's top plane, which a climbing
// ray leaves through into the air (no refraction and no total internal reflection there; sky is true when nothing was drawn beyond, so the sky along
// the ray shows). seen is false when it leaves through an open face into the void or runs WALK_COLUMNS columns: the water is infinitely deep.
const int X_SCENE = 0, X_TOP = 1, X_FACE = 2, X_DEEP = 3;
float pathInWater(vec3 start, vec3 v, float top, float scene, out bool seen, out bool sky, out int exitKind) {
  sky = false;
  vec2 cell = floor((start.xy + v.xy * PANE_STEP) / 256.0);
  vec2 delta = vec2(v.x != 0.0 ? 256.0 / abs(v.x) : NODEPTH, v.y != 0.0 ? 256.0 / abs(v.y) : NODEPTH);
  vec2 next = vec2(v.x > 0.0 ? ((cell.x + 1.0) * 256.0 - start.x) / v.x : v.x < 0.0 ? (cell.x * 256.0 - start.x) / v.x : NODEPTH,
    v.y > 0.0 ? ((cell.y + 1.0) * 256.0 - start.y) / v.y : v.y < 0.0 ? (cell.y * 256.0 - start.y) / v.y : NODEPTH);
  bool drawn = scene < NODEPTH * 0.5;
  float h = top;
  for (int i = 0; i < WALK_COLUMNS; i++) {
    float leave = min(next.x, next.y);
    float up = v.z > 0.0 ? max((h - start.z) / v.z, 0.0) : NODEPTH;
    if (scene <= leave && scene <= up) { seen = drawn; exitKind = X_SCENE; return scene; }
    if (v.z > 0.0 && up <= leave) { seen = true; sky = !drawn; exitKind = X_TOP; return up; }
    if (leave >= NODEPTH) break;
    if (next.x < next.y) { cell.x += sign(v.x); next.x += delta.x; } else { cell.y += sign(v.y); next.y += delta.y; }
    float height = waterOf(columnAt(cell));
    if (start.z + v.z * leave >= height) { seen = drawn; exitKind = X_FACE; return leave; }
    h = height;
  }
  seen = false;
  exitKind = X_DEEP;
  return NODEPTH;
}

${flat ? '' : `// The screen texel (uv) of an eye-space point; on is false off the screen or behind the eye (the reference's NaN read).
vec2 screenOf(vec3 qe, out bool on) {
  vec2 s = 0.5 + 0.5 * qe.xy / (max(-qe.z, 1.0e-6) * u_tan);
  on = qe.z < 0.0 && s.x >= 0.0 && s.y >= 0.0 && s.x <= 1.0 && s.y <= 1.0;
  return s;
}
float depthAt(sampler2D depth, vec2 s) { return depthOf(textureLod(depth, s, 0.0).r); }
// MSAA silhouettes behind the water (coverShare of view3d-water.js). The opaque target is cleared to the background at alpha 0 and resolved from 4
// samples, so a pixel an edge crosses holds the covered share's colour mixed with the clear colour (its alpha the share) and one sample's depth. Where
// that depth is the clear value but the pixel is covered in part, the covered share lies at its neighbours' depth: the nearest drawn depth of the four
// neighbours, taken only if it lies behind the water fragment (else NODEPTH: the silhouette of something in front keeps the rule it had).
bool partlyCovered(float a) { return a > 0.5 / 255.0 && a < 254.5 / 255.0; }
float silhouetteDepth(sampler2D depth, sampler2D colour, vec2 s, float fragZ) {
  if (!partlyCovered(textureLod(colour, s, 0.0).a)) return NODEPTH;
  vec2 px = 1.0 / u_res;
  float z = min(min(depthAt(depth, s + vec2(px.x, 0.0)), depthAt(depth, s - vec2(px.x, 0.0))), min(depthAt(depth, s + vec2(0.0, px.y)), depthAt(depth, s - vec2(0.0, px.y))));
  return z < NODEPTH * 0.5 && z > fragZ ? z : NODEPTH;
}
// The covered share's own colour: the resolved colour with the clear colour's share taken out.
vec3 coveredColour(vec4 c) { return partlyCovered(c.a) ? clamp((c.rgb - (1.0 - c.a) * u_background) / c.a, 0.0, 1.0) : c.rgb; }
// edgeFade of view3d-water.js: the share of the bend a sample at screen texel s keeps (0 at the screen's edge, 1 from EDGE_FADE inwards).
float edgeFade(vec2 s) { return smoothstep(0.0, EDGE_FADE, min(min(s.x, 1.0 - s.x), min(s.y, 1.0 - s.y))); }
// The grid height of the point the opaque pass drew at view depth z in the texel at s.
float heightAt(vec2 s, float z) { return u_camLocal.z + (u_eyeToGrid * vec3((s * 2.0 - 1.0) * u_tan * z, -z)).z; }
float planeTolerance(float z) { return max(PLANE_TOLERANCE, PLANE_TOLERANCE_SHARE * z); }
// march of view3d-water.js in eye space: from origin (view depth originZ) along dir, which gains rate of view depth a metre, MARCH_STEPS linear steps
// to span metres, the first crossing behind the depth refined by REFINE_STEPS bisections, a true hit when within the thickness behind the depth read
// and that depth is no nearer than originZ.
// at and z are the hit's texel and the depth read there (for no hit the last step's); cross and crossAt the metres along dir to the crossing,
// interpolated in the ray's gap to the depth between the bracket's last read in front and the hit's, and its texel (the pixel shown).
const int M_HIT = 0, M_OFFSCREEN = 1, M_NOTHING = 2, M_LOST = 3, M_OFF = 4;
float gapOf(float z, float s, float originZ, float rate) { return z < NODEPTH * 0.5 ? z - (originZ + s * rate) : NODEPTH; }
// marchWith takes the step counts (the structure march's are its own); marchRay is the march with MARCH_STEPS and REFINE_STEPS.
int marchWith(sampler2D depth, vec3 origin, float originZ, vec3 dir, float rate, float span, int steps, int refine, out vec2 at, out float z, out float cross,
    out vec2 crossAt) {
  float front = 0.0, frontGap = NODEPTH, last = NODEPTH;
  bool wasFront = true;
  at = vec2(0.5);
  z = NODEPTH;
  cross = 0.0;
  crossAt = at;
  for (int k = 1; k <= steps; k++) {
    float s = span * float(k) / float(steps);
    bool on;
    vec2 su = screenOf(origin + dir * s, on);
    if (!on) return M_OFFSCREEN;
    float zs = depthAt(depth, su);
    last = zs;
    at = su;
    z = zs;
    if (!(zs <= originZ + s * rate)) { front = s; frontGap = gapOf(zs, s, originZ, rate); wasFront = true; continue; }
    float hit = s, hitZ = zs, lo = front, loGap = wasFront ? frontGap : NODEPTH;
    vec2 hitAt = su;
    if (wasFront) {
      for (int j = 0; j < refine; j++) {
        float mid = (lo + hit) * 0.5;
        bool onMid;
        vec2 mu = screenOf(origin + dir * mid, onMid);
        float zm = onMid ? depthAt(depth, mu) : NODEPTH;
        if (!(zm <= originZ + mid * rate)) { lo = mid; loGap = gapOf(zm, mid, originZ, rate); } else { hit = mid; hitAt = mu; hitZ = zm; }
      }
    }
    float hitGap = originZ + hit * rate - hitZ;
    if (hitZ >= originZ && hitGap <= max(MARCH_THICKNESS, MARCH_THICKNESS_SHARE * hitZ)) {
      at = hitAt;
      z = hitZ;
      cross = loGap < NODEPTH * 0.5 && loGap + hitGap > 0.0 ? lo + (hit - lo) * loGap / (loGap + hitGap) : hit;
      bool onCross;
      crossAt = screenOf(origin + dir * cross, onCross);
      return M_HIT;
    }
    wasFront = false;
  }
  return last < NODEPTH * 0.5 ? M_LOST : M_NOTHING;
}
int marchRay(sampler2D depth, vec3 origin, float originZ, vec3 dir, float rate, float span, out vec2 at, out float z, out float cross, out vec2 crossAt) {
  return marchWith(depth, origin, originZ, dir, rate, span, MARCH_STEPS, REFINE_STEPS, at, z, cross, crossAt);
}
// oceanSeen of view3d-water.js: the ocean's displayed colour where a ray in the air meets it beyond an open face over the void (flat waves,
// bottomless, lit, the void look).
vec3 oceanSeen(int voidLook, vec3 dir, float distance) {
  vec4 o0 = w_water(voidLook, 0), o1 = w_water(voidLook, 1), o2 = w_water(voidLook, 2), o3 = w_water(voidLook, 3);
  vec3 fog = vec3(w_s2l(o0.r), w_s2l(o0.g), w_s2l(o0.b));
  float kd = o0.a, ks = 1.0 / max(o1.x, 0.3);
  float inScatter = pow(min(kd / (kd + ks) * (1.0 - pow(0.98, (kd + ks) * MAX_PATH)), 1.0), 1.0 / 1.7);
  float transmittance = pow(0.98, MAX_PATH * kd);
  vec3 up = vec3(0.0, 0.0, 1.0);
  float g = w_reflectAt(voidLook, dir.z), k = min(1.0, 3.0 * g * g);
  vec3 glint = w_punctual(up, -dir, o1.xyz, o2.rgb, o1.w) * o3.rgb;
  vec3 extra = fog * (inScatter * (1.0 - k)) + w_radiance(voidLook, reflect(dir, up)) * (k * g) + glint;
  float through = transmittance * (1.0 - k);
  return vec3(w_displayed(voidLook, through, 0.0, extra.r), w_displayed(voidLook, through, 0.0, extra.g), w_displayed(voidLook, through, 0.0, extra.b));
}
// What a ray shows where its walk ended (the beyond of followWater): SHOW_SAMPLE what was drawn (the texel the caller holds), SHOW_SKY the sky along
// dir, SHOW_SEA the ocean (oceanSeen at distance), SHOW_NONE nothing (infinitely deep). from is where the walk began, before the distance from the
// eye to there, along the distance to what the march found along dir (NODEPTH for nothing).
const int SHOW_NONE = 0, SHOW_SAMPLE = 1, SHOW_SKY = 2, SHOW_SEA = 3;
int beyondOf(vec3 from, float before, vec3 dir, int exitKind, float path, float along, out float distance) {
  distance = 0.0;
  bool found = along < NODEPTH * 0.5;
  if (exitKind == X_SCENE) return found ? SHOW_SAMPLE : SHOW_NONE;
  if (exitKind != X_FACE) return SHOW_NONE;
  bool ocean = u_voidCol.x < -2.5;
  if (ocean && dir.z < 0.0) {
    float h = (u_voidCol.y - from.z) / dir.z;
    vec3 x = from + dir * h;
    if (h >= path && !(along <= h) && columnAt(floor(x.xy / 256.0)).z < -1.5) { distance = before + h; return SHOW_SEA; }
  }
  if (found) return SHOW_SAMPLE;
  if (ocean && dir.z >= 0.0) return SHOW_SKY;
  return SHOW_NONE;
}
// The surface's upward normal the ray leaving through the top plane at e is bent at (the waves there under that column's look, at REFRACT_SLOPE);
// the wave texture is read with the gradients gx, gy of the fragment's own position scaled by grow (the read is in non-uniform control flow).
vec3 w_waveGrad(vec2 local, vec2 phase, vec2 s, vec2 gx, vec2 gy) {
  float wx = local.x + (cos(u_phase.x + ${WARP[0]} * local.x) + sin(u_phase.y + ${WARP[1]} * local.y)) * ${f(WARP[2])};
  return W_NORMAL_GRAD(phase + vec2(wx * s.x, local.y * s.y), gx * s, gy * s).xyz * 2.0 - 1.0;
}
vec3 exitNormalAt(vec3 e, int look, vec2 gx, vec2 gy) {
  vec4 a = w_water(look, 2), b = w_water(look, 3);
  vec3 wv = (w_waveGrad(e.xy, u_layer0, vec2(${LAYERS[0][0]}, ${LAYERS[0][1]}), gx, gy) + w_waveGrad(e.xy, u_layer1, vec2(${LAYERS[1][0]}, ${LAYERS[1][1]}), gx, gy) * 0.4
    + w_waveGrad(e.xy, u_layer2, vec2(${LAYERS[2][0]}, ${LAYERS[2][1]}), gx, gy) * 0.6) * 0.5;
  vec3 n = normalize(vec3(wv.x * a.a, wv.y * b.a, wv.z));
  return normalize(vec3(n.xy * REFRACT_SLOPE, n.z));
}
// The grid point (camera-region-local) the opaque pass drew at view depth z in the texel at s.
vec3 gridAt(vec2 s, float z) { return u_camLocal + u_eyeToGrid * vec3((s * 2.0 - 1.0) * u_tan * z, -z); }
#ifdef MIRROR
// The planar mirror (view3d-reflect.js, view3d-planes.js). mirrorColor is the opaque scene above this water's plane (u_mirrorHeight) drawn
// by a camera at the eye reflected about it, black at alpha 0 where nothing was drawn (read with linear filtering: alpha is the share covered, and the
// colour is premultiplied by it); mirrorDepth its depth, with this frame's near and far. u_mirrorOn is the plane's share of the mirror (eased in and
// out as it gains or loses one; 0: the sky alone).
uniform sampler2D mirrorColor;
uniform sampler2D mirrorDepth;
uniform float u_mirrorOn;
uniform float u_mirrorHeight;
#define MIRROR_SHARE u_mirrorOn
const float MIRROR_WAVE = ${f(MIRROR_WAVE)};
const float MIRROR_REACH = ${f(MIRROR_REACH)};
// mirrorEye of view3d-reflect.js: a grid point (camera-region-local) in the mirror camera's eye space (its axes the eye's reflected, right reversed).
vec3 mirrorEye(vec3 x) {
  vec3 d = x - vec3(u_camLocal.xy, 2.0 * u_mirrorHeight - u_camLocal.z);
  vec3 t = transpose(u_eyeToGrid) * vec3(d.xy, -d.z);
  return vec3(-t.x, t.y, t.z);
}
// The distance from the mirror camera to what it drew at texel s, or NODEPTH.
float mirrorDistance(vec2 s) {
  float z = depthOf(textureLod(mirrorDepth, s, 0.0).r);
  return z < NODEPTH * 0.5 ? z * length(vec3((s * 2.0 - 1.0) * u_tan, 1.0)) : NODEPTH;
}
// What the mirror shows at texel s (on: the texel is on the mirror; at: where it is in the mirror's texture), from a water point dist from the eye:
// its displayed colour (the coverage taken out) and in alpha the share it covers (0: the sky shows). along is the reflected stretch's length, from the
// water to what was reflected (the mirror camera sees it dist + along away). It is hazed by the caller, over the reflected leg (legWalk).
vec4 mirrorReadAt(vec2 s, vec2 at, bool on, float dist, out float along) {
  along = 0.0;
  if (!on) return vec4(0.0);
  vec4 c = textureLod(mirrorColor, at, 0.0);
  if (!(c.a > 0.0)) return vec4(0.0);
  float z = depthOf(textureLod(mirrorDepth, at, 0.0).r);
  float d = z < NODEPTH * 0.5 ? z * length(vec3((s * 2.0 - 1.0) * u_tan, 1.0)) : NODEPTH;
  along = d < NODEPTH * 0.5 ? max(d - dist, 0.0) : MIRROR_REACH; // at a silhouette the nearest depth texel may be the clear value
  return vec4(clamp(c.rgb / c.a, 0.0, 1.0), c.a);
}
vec4 mirrorRead(vec2 s, bool on, float dist, out float along) { return mirrorReadAt(s, s, on, dist, along); }
// The surface's reflection (region water and the ocean): the mirror read along r, the reflected ray about the wave normal, from the water point p. The
// texel straight above p in the mirror (where flat water reflects it) gives the reflected ray's reach; the point that far along r is read (one
// reprojection step), so the waves move the reflection by what the reflected ray meets.
vec4 mirrorAt(vec3 p, vec3 r, float dist, out float along) {
  bool on0;
  vec2 s0 = screenOf(mirrorEye(p), on0);
  float d0 = on0 ? mirrorDistance(s0) : NODEPTH;
  float reach = d0 < NODEPTH * 0.5 ? clamp(d0 - dist, 0.0, MIRROR_REACH) : MIRROR_REACH;
  bool on;
  vec2 s = screenOf(mirrorEye(p + r * reach), on);
  return mirrorRead(s, on, dist, along);
}
// A pane's reflection from its water's mirror (where no mirror of the pane's own plane applies): a face is not the mirror's plane, so the mirror is
// read for the direction alone (what lies far along r as the mirror camera sees it), for a reflected ray that climbs; else nothing (the sky shows).
vec4 mirrorToward(vec3 p, vec3 r, float dist, out float along) {
  along = 0.0;
  if (!(r.z > 0.0)) return vec4(0.0);
  bool on;
  vec2 s = screenOf(mirrorEye(vec3(u_camLocal.xy, 2.0 * u_mirrorHeight - u_camLocal.z) + r), on);
  return mirrorRead(s, on, dist, along);
}
${pane ? `// The mirrors of the panes' own planes (view3d-planes.js with slots). While u_paneMirror is 1, mirrorColor and mirrorDepth hold up to
// PANE_SLOTS mirrors side by side, one per vertical plane in view (u_panePlane[k]: the axis, 0 for x and 1 for y; the plane's coordinate,
// camera-region-local; its outward sign, the side the eye is on; the plane's share of its mirror, 0 for none), each drawn by a camera at the eye
// reflected about that plane (paneMirrorEye: mirrorEye of view3d-reflect.js for a vertical plane).
uniform float u_paneMirror;
uniform vec4 u_panePlane[${PANE_SLOTS}];
vec3 paneMirrorEye(vec3 x, vec4 plane) {
  bool alongX = plane.x < 0.5;
  vec3 e = u_camLocal;
  vec3 d = x - (alongX ? vec3(2.0 * plane.y - e.x, e.yz) : vec3(e.x, 2.0 * plane.y - e.y, e.z));
  vec3 t = transpose(u_eyeToGrid) * (alongX ? vec3(-d.x, d.yz) : vec3(d.x, -d.y, d.z));
  return vec3(-t.x, t.y, t.z);
}
// The slot of the plane the pane fragment at p with the face normal face lies in, or -1.
int paneSlot(vec3 p, vec3 face) {
  if (u_paneMirror < 0.5) return -1;
  for (int k = 0; k < ${PANE_SLOTS}; k++) {
    vec4 plane = u_panePlane[k];
    if (!(plane.w > 0.0)) continue;
    bool alongX = plane.x < 0.5;
    float n = alongX ? face.x : face.y, at = alongX ? p.x : p.y;
    if (n * plane.z > 0.5 && abs(at - plane.y) < 0.5) return k;
  }
  return -1;
}
// The direction r as slot k's mirror camera sees it (what lies far along r).
vec3 paneMirrorDir(vec3 r, vec4 plane) {
  vec3 t = transpose(u_eyeToGrid) * (plane.x < 0.5 ? vec3(-r.x, r.yz) : vec3(r.x, -r.y, r.z));
  return vec3(-t.x, t.y, t.z);
}
// The read of slot k's mirror at the mirror camera's eye-space point q: paneMirrorEye(x) for a point x on the pane (exact for the flat pane: it gives
// the texel of x's reflection), or paneMirrorDir(r) for what lies far along r.
vec4 paneRead(int k, vec3 q, float dist, out float along) {
  bool on;
  vec2 s = screenOf(q, on);
  vec2 at = vec2((float(k) + clamp(s.x, 0.5 / u_res.x, 1.0 - 0.5 / u_res.x)) / ${PANE_SLOTS}.0, s.y);
  return mirrorReadAt(s, at, on, dist, along);
}` : ''}
#else
#define MIRROR_SHARE 0.0
#endif
// scatterAt of view3d-aerial-glsl.js: the scatter colour of a look at the glow argument q.
vec3 w_scatterAt(int look, float q) {
  float knots[9] = float[9](0.0, 1.0 / 64.0, 1.0 / 16.0, 1.0 / 8.0, 0.25, 0.5, 1.0, 1.5, 2.0);
  q = clamp(q, 0.0, 2.0);
  int k = 0;
  for (int i = 0; i < 7; i++) if (q > knots[k + 1]) k++;
  float t = clamp((q - knots[k]) / (knots[k + 1] - knots[k]), 0.0, 1.0);
  return mix(texelFetch(u_lookTex, ivec2(2 + k, look), 0).rgb, texelFetch(u_lookTex, ivec2(3 + k, look), 0).rgb, t);
}
// ADR 0076 amended: the reflected leg's haze, legPieces of view3d-aerial.js and the haze pass's walk (view3d-aerial-glsl.js) from the
// water point o along the reflected ray dir instead of from the eye: through each fog box the leg crosses, in order, Beer-Lambert with no cap. The haze
// pass hazes the eye's leg, which ends at the water, so a leg starts there and no stretch is hazed twice. Pieces before cut (what the mirror shows)
// give Tn and An; all of them, to dist (NODEPTH: the sky), give Tf and Af. A column's stretch on either side of the cut is sampled on its own, as in
// legPieces, and consecutive pieces of one look are taken as one (Beer-Lambert over their sum: the same light).
struct Leg { vec3 T; vec3 A; vec3 Tn; vec3 An; int look; float len; bool cut; };
void legFlush(inout Leg g, vec3 eyeDir, vec3 dir) {
  if (g.look < 0 || !(g.len > 0.0)) return;
  vec3 ext = texelFetch(u_lookTex, ivec2(0, g.look), 0).xyz;
  vec3 l = texelFetch(u_lookTex, ivec2(1, g.look), 0).xyz;
  float q = 1.0 - dot(eyeDir, vec3(l.y, max(l.z, -0.1), l.x)) * max(0.0, dot(dir, l));
  vec3 tr = exp(-ext * g.len);
  g.A += w_scatterAt(g.look, q) * g.T * (1.0 - tr);
  g.T *= tr;
  g.len = 0.0;
}
// The ray's stretch [a, b] clipped to heights [lo, hi] (clipToSlab, from o).
vec2 legSlab(vec3 o, vec3 dir, float a, float b, float lo, float hi) {
  if (dir.z == 0.0) return o.z >= lo && o.z <= hi ? vec2(a, b) : vec2(0.0);
  float t1 = (lo - o.z) / dir.z, t2 = (hi - o.z) / dir.z;
  return vec2(max(a, min(t1, t2)), min(b, max(t1, t2)));
}
// One look's box over a column (r: its texel) between a and b along the leg. The pieces from the cut on are the far leg's: the near leg's light is
// kept as the first of them starts (one flush for both a new look and the cut, so the walk compiles to little: SwiftShader pays for its size on
// every water fragment).
void legBox(inout Leg g, int look, vec4 r, float a, float b, float cut, vec3 o, vec3 dir, vec3 eyeDir) {
  vec2 inside = legSlab(o, dir, a, b, r.w, r.y + texelFetch(u_lookTex, ivec2(0, look), 0).w);
  if (inside.y <= inside.x) return;
  bool cutHere = !g.cut && inside.x >= cut;
  if (cutHere || look != g.look) legFlush(g, eyeDir, dir);
  if (cutHere) { g.Tn = g.T; g.An = g.A; g.cut = true; }
  g.look = look;
  g.len += inside.y - inside.x;
}
// The stretch [a, b] of column r's ray, by its look or, in a parcel-split column, by its cell samples (from the walk's budget): one call of legBox.
void legSpan(inout Leg g, vec4 r, float a, float b, float cut, vec3 o, vec3 dir, vec3 eyeDir, inout int budget) {
  bool split = r.z > -0.5 && budget > 0;
  vec2 span = split ? legSlab(o, dir, a, b, r.w, r.y + 256.0) : vec2(a, b);
  if (!(span.y > span.x)) return;
  float len = span.y - span.x;
  int n = split ? max(1, min(min(int(ceil(len / 4.0)), ${SPLIT_PIECES}), budget)) : 1;
  if (split) budget -= n;
  for (int k = 0; k < ${SPLIT_PIECES}; k++) {
    if (k >= n) break;
    float a1 = span.x + float(k) * len / float(n), b1 = span.x + float(k + 1) * len / float(n);
    legBox(g, split ? w_lookAt(o + dir * (0.5 * (a1 + b1))) : int(r.x + 0.5), r, a1, b1, cut, o, dir, eyeDir);
  }
}
// beyond of view3d-aerial-glsl.js from o: from column c (offset from the camera's region), entered at s0, the leg reaches no box of the window.
bool legBeyond(vec2 c, vec3 o, vec3 dir, float s0) {
  vec2 w = floor(u_camRegion + 0.5) + c - floor(u_window + 0.5);
  float z = o.z + dir.z * s0;
  return u_rect.x > u_rect.z || (w.x < u_rect.x && dir.x <= 0.0) || (w.x > u_rect.z && dir.x >= 0.0) ||
    (w.y < u_rect.y && dir.y <= 0.0) || (w.y > u_rect.w && dir.y >= 0.0) || (z > u_zRange.y && dir.z >= 0.0) || (z < u_zRange.x && dir.z <= 0.0);
}
// Outside the listed regions' columns and heading away from them: only the void's box is left.
bool legAway(vec2 c, vec3 dir) {
  vec2 w = floor(u_camRegion + 0.5) + c - floor(u_window + 0.5);
  return u_legRect.x > u_legRect.z || (w.x < u_legRect.x && dir.x <= 0.0) || (w.x > u_legRect.z && dir.x >= 0.0) ||
    (w.y < u_legRect.y && dir.y <= 0.0) || (w.y > u_legRect.w && dir.y >= 0.0);
}
// The walk: column by column (a 2D DDA from the water point), each column's stretch on either side of the cut on its own; then, past MAX_COLUMNS or
// once only the void is left (legAway), the rest of the leg through the void's box as one more stretch (ADR 0070's void tail, the same light as
// the column-by-column walk, whose pieces of one look are taken as one). Without LEGS (the haze off) the leg is clear.
void legWalk(vec3 o, vec3 dir, float cut, float dist, vec3 eyeDir, out vec3 Tn, out vec3 An, out vec3 Tf, out vec3 Af) {
  Leg g = Leg(vec3(1.0), vec3(0.0), vec3(1.0), vec3(0.0), -1, 0.0, false);
#ifdef LEGS
  vec2 c = floor(o.xy / 256.0);
  vec2 delta = vec2(dir.x != 0.0 ? 256.0 / abs(dir.x) : NODEPTH, dir.y != 0.0 ? 256.0 / abs(dir.y) : NODEPTH);
  vec2 next = vec2(dir.x > 0.0 ? ((c.x + 1.0) * 256.0 - o.x) / dir.x : dir.x < 0.0 ? (c.x * 256.0 - o.x) / dir.x : NODEPTH,
    dir.y > 0.0 ? ((c.y + 1.0) * 256.0 - o.y) / dir.y : dir.y < 0.0 ? (c.y * 256.0 - o.y) / dir.y : NODEPTH);
  float s0 = 0.0;
  int budget = ${SPLIT_BUDGET};
  for (int i = 0; i <= ${MAX_COLUMNS}; i++) {
    if (legBeyond(c, o, dir, s0)) break;
    bool tail = i == ${MAX_COLUMNS} || legAway(c, dir);
    if (tail && u_voidCol.x > -2.5) break;
    float s1 = tail ? dist : min(min(next.x, next.y), dist);
    vec4 r = tail ? vec4(u_void, u_voidCol.y, -3.0, u_voidCol.z) : columnAt(c);
    if (r.z > -1.5 || r.z < -2.5) {
      bool across = cut > s0 && cut < s1;
      for (int side = 0; side < 2; side++) {
        if (side == 1 && !across) break;
        legSpan(g, r, side == 0 ? s0 : cut, side == 0 && across ? cut : s1, cut, o, dir, eyeDir, budget);
      }
    }
    s0 = s1;
    if (tail || s1 >= dist) break;
    if (next.x < next.y) { c.x += sign(dir.x); next.x += delta.x; } else { c.y += sign(dir.y); next.y += delta.y; }
  }
  legFlush(g, eyeDir, dir);
#endif
  Tf = g.T;
  Af = min(g.A, vec3(10.0));
  Tn = g.cut ? g.Tn : g.T;
  An = min(g.cut ? g.An : g.A, vec3(10.0));
}
// legEyeDir of view3d-aerial.js: the leg as the mirror camera of the plane with normal n sees it (its glow term's eye direction).
vec3 legEyeDir(vec3 dir, vec3 n) {
  vec3 t = transpose(u_eyeToGrid) * (dir - n * (2.0 * dot(dir, n)));
  return vec3(-t.x, t.y, t.z);
}
// hazeLinear of view3d-aerial.js: linear light after the leg's haze (T and A from legWalk), at look s's HDR scale; unchanged without the haze.
vec3 legHazed(vec3 lin, vec3 T, vec3 A, int s) {
#ifdef LEGS
  float hdr = texelFetch(u_lookTex, ivec2(1, s), 0).w;
  vec3 b = hdr == 0.0 ? clamp(A * 2.0, 0.0, 1.0) : max(A * 2.0, 0.0);
  b = vec3(w_s2l(b.r), w_s2l(b.g), w_s2l(b.b)) * (hdr == 0.0 ? 1.0 : hdr);
  return clamp(lin * T.r + b, 0.0, 1.0);
#else
  return lin;
#endif
}
// A pane's reflected leg's walk and, where its view ray leaves the water into the air (airLeg >= 0), the walk of the leg beyond,
// from where it leaves to what it meets or the sky, with the eye's own view of its direction (the haze pass hazes the eye's stretch to the water, so no
// stretch is hazed twice): one legWalk in a loop run a second time only there, so the walk's code is in the shader once. WALKS(dir, eyeDir) sets Tn,
// An, Tf, Af for the reflected leg along dir and hazes behind over the leg in the air. Only the panes walk the leg in the air: on SwiftShader the
// loop cost the surfaces and the ocean a tenth of the frame wherever the haze is on, and a surface's ray seldom leaves its water into the air.
#ifdef LEGS
#define WALKS(rDir, rEye) { \
    int walks = airLeg >= 0.0 && shows != SHOW_NONE ? 2 : 1; \
    for (int w = 0; w < walks; w++) { \
      bool air = w == 1; \
      vec3 tn, an, tf, af; \
      legWalk(air ? airFrom : p, air ? airDir : rDir, air ? NODEPTH : (mirrorSeen.a > 0.0 ? mirrorAlong : NODEPTH), air ? max(airLeg, 0.0) : NODEPTH, \
        air ? transpose(u_eyeToGrid) * airDir : rEye, tn, an, tf, af); \
      if (air) { \
        vec3 hz = legHazed(w_linearOf(look, behind), tf, af, look); \
        behind = vec3(w_toneForward(look, w_l2s(hz.r)), w_toneForward(look, w_l2s(hz.g)), w_toneForward(look, w_l2s(hz.b))); \
      } else { Tn = tn; An = an; Tf = tf; Af = af; } \
    } \
  }
#else
#define WALKS(rDir, rEye) legWalk(p, rDir, NODEPTH, NODEPTH, rEye, Tn, An, Tf, Af);
#endif
// A displayed colour as linear light through look s's display step.
vec3 w_linearOf(int s, vec3 shown) {
  return vec3(w_s2l(w_toneInverse(s, shown.r)), w_s2l(w_toneInverse(s, shown.g)), w_s2l(w_toneInverse(s, shown.b)));
}
`}
${ocean ? '' : `// The bed trace: traceBed of view3d-water.js. The tile's drape coordinate of a grid point (the square's nearest point outside it), and the
// bed's height there: the water's top less the property texture's depth (bedDepth: in the range the tile states, u_depthRange; 0: it states none, its codes
// reach DEPTH_RANGE and a saturated one is of unknown depth).
vec2 bedUv(vec2 xy) { return clamp(vec2((xy.x - u_tile.x) / u_tile.z, 1.0 - (xy.y - u_tile.y) / u_tile.z), 0.0, 1.0); }
float bedRange() { return u_depthRange > 0.0 ? u_depthRange : DEPTH_RANGE; }
float bedDepthOf(float c) { return u_depthRange > 0.0 || c < UNKNOWN_CODE ? bedRange() * c * c : UNKNOWN_DEPTH; }
// How the bed goes on past the tile's edge for a ray that leaves the tile (ADR 0098; pastEdge of view3d-shelf.js): at the edge's depth (a neighbour's ground
// follows: the edge fade); as the shelf (shelfFall, shelfShare), the floor under the ocean at the same level; or mirrored, where an open face reflects the ray.
const int PAST_EDGE = 0, PAST_SHELF = 1, PAST_MIRROR = 2, PAST_OPEN = 3;
int bedPast = PAST_EDGE;
vec2 outsideOf(vec2 xy) { return xy - clamp(xy, u_tile.xy, u_tile.xy + u_tile.z); }
vec2 foldedIn(vec2 xy) { return xy - 2.0 * outsideOf(xy); }
float shelfFall(float d) { return d < ${f(SHELF_EASE)} ? ${f(SHELF_SLOPE / 2 / SHELF_EASE)} * d * d : ${f(SHELF_SLOPE)} * (d - ${f(SHELF_EASE / 2)}); }
float bedDepthAt(vec2 xy) {
  return bedDepthOf(textureLod(u_propTex, bedUv(bedPast == PAST_MIRROR ? foldedIn(xy) : xy), 0.0).r) + (bedPast == PAST_SHELF ? shelfFall(length(outsideOf(xy))) : 0.0);
}
float bedHeight(vec2 xy, float top) { return top - bedDepthAt(xy); }
${CAUSTIC_GAIN_GLSL}float bedLimit(vec3 start, vec3 dir, float top) {
  return dir.z < 0.0 ? (start.z - (top - bedRange()) + 0.01) / -dir.z : dir.z > 0.0 ? max((top - start.z) / dir.z, 0.0) : NODEPTH;
}
float leaveAt(float o, float d, float lo, float hi) { return d > 0.0 ? (hi - o) / d : d < 0.0 ? (lo - o) / d : NODEPTH; }
const int B_HIT = 0, B_EXIT = 1, B_NONE = 2, B_UNKNOWN = 3;
int traceBed(vec3 start, vec3 dir, float top, float limit, bool bounded, out float s, out vec3 point) {
  float leaves = bounded ? max(0.0, min(leaveAt(start.x, dir.x, u_tile.x, u_tile.x + u_tile.z), leaveAt(start.y, dir.y, u_tile.y, u_tile.y + u_tile.z)))
    : NODEPTH;
  float ratio = max(bedRange() / DEPTH_RANGE, 1.0);
  int steps = clamp(int(ceil(float(BED_STEPS) * sqrt(ratio))), BED_STEPS, BED_MOST_STEPS);
  float reach = min(max(limit, 0.0), BED_MAX_PATH * ratio);
  float end = min(reach, leaves);
  float lo = 0.0, gLo = start.z - bedHeight(start.xy, top);
  for (int k = 1; k <= steps; k++) {
    float f = float(k) / float(steps), sk = end * f * f;
    vec3 q = start + dir * sk;
    float g = q.z - bedHeight(q.xy, top);
    if (g > 0.0) { lo = sk; gLo = g; continue; }
    float hi = sk, gHi = g;
    for (int j = 0; j < BED_REFINE; j++) {
      float mid = (lo + hi) * 0.5;
      vec3 qm = start + dir * mid;
      float gm = qm.z - bedHeight(qm.xy, top);
      if (gm > 0.0) { lo = mid; gLo = gm; } else { hi = mid; gHi = gm; }
    }
    s = gLo > 0.0 && gLo - gHi > 0.0 ? lo + (hi - lo) * gLo / (gLo - gHi) : hi;
    point = start + dir * s;
    return B_HIT;
  }
  s = end;
  point = start + dir * end;
  return leaves < reach ? B_EXIT : gLo > UNKNOWN_DEPTH * 0.5 ? B_UNKNOWN : B_NONE;
}
// exitShare of view3d-water.js: the edge fade's share of the bend at a bed hit past the tile's edge.
float exitShare(vec3 q) {
  float beyond = max(max(max(u_tile.x - q.x, q.x - u_tile.x - u_tile.z), max(u_tile.y - q.y, q.y - u_tile.y - u_tile.z)), 0.0);
  return 1.0 - smoothstep(0.0, EXIT_FADE, beyond);
}
// The structure field: traceField, fieldNormal and structureShade of view3d-water.js. Its two squares (the fine one near the eye, then the
// coarse one) lie side by side in the textures, n texels each. The texel (i, j, level) of a point; false outside both. A solid of a texel is (i, j, level,
// layer), layer 0 the first from above and 1 the second.
bool fieldTexel(vec2 xy, out ivec3 t) {
  vec2 c = floor((xy - u_field.xy) / u_field.z);
  t = ivec3(c, 0);
  if (c.x >= 0.0 && c.y >= 0.0 && c.x < u_field.w && c.y < u_field.w) return true;
  if (!(u_fieldFar.z > 0.0)) return false;
  c = floor((xy - u_fieldFar.xy) / u_fieldFar.z);
  t = ivec3(c, 1);
  return c.x >= 0.0 && c.y >= 0.0 && c.x < u_fieldFar.w && c.y < u_fieldFar.w;
}
// Both solids' heights (grid): top and bottom, then the second's.
vec4 fieldColumnsAt(ivec3 t) { return u_fieldLo.w + texelFetch(u_fieldColumns, ivec2(t.x + t.z * int(u_field.w), t.y), 0); }
// Whether a point lies in a solid of the field, from its bottom to its top.
bool inColumn(vec3 q) {
  ivec3 t;
  if (!fieldTexel(q.xy, t)) return false;
  vec4 c = fieldColumnsAt(t);
  return (q.z <= c.r && q.z >= c.g) || (q.z <= c.b && q.z >= c.a);
}
vec3 fieldNormal(vec3 q, float size, vec3 fallback) {
  vec2 g = vec2(0.0);
  for (int b = -FIELD_NORMAL_REACH; b <= FIELD_NORMAL_REACH; b++) {
    for (int a = -FIELD_NORMAL_REACH; a <= FIELD_NORMAL_REACH; a++) {
      if (inColumn(q + vec3(float(a) * size, float(b) * size, 0.0))) g += vec2(a, b);
    }
  }
  float l = length(g);
  return l > 0.5 ? vec3(-g / l, 0.0) : fallback;
}
// The ray's stretch inside the structures' bounds (fieldSpan): [a, b] and the face it entered through (0 x, 1 y, 2 z, -1 from inside).
vec2 fieldSpan(vec3 o, vec3 d, float end, out int axis) {
  float a = 0.0, b = end;
  axis = -1;
  vec3 lo = u_fieldLo.xyz, hi = u_fieldHi;
  for (int k = 0; k < 3; k++) {
    if (d[k] == 0.0) { if (o[k] < lo[k] || o[k] > hi[k]) return vec2(0.0); continue; }
    float t1 = (lo[k] - o[k]) / d[k], t2 = (hi[k] - o[k]) / d[k];
    if (min(t1, t2) > a) { a = min(t1, t2); axis = k; }
    b = min(b, max(t1, t2));
  }
  return vec2(a, b);
}
const int F_NONE = 0, F_HIT = 1;
#ifdef FIELD
// The walk over the field's texels (traceField and gridWalk of view3d-water.js). squareSpan: a square's stretch of the ray within
// [s0, s1] (x and y only), the side it comes in through (axis; kept where it starts inside) and leaves through (out; -1 where it ends inside).
vec2 squareSpan(vec3 o, vec3 d, vec4 f, float s0, float s1, inout int axis, out int leaves) {
  float a = s0, b = s1, side = f.z * f.w;
  leaves = -1;
  for (int k = 0; k < 2; k++) {
    if (d[k] == 0.0) { if (o[k] < f[k] || o[k] > f[k] + side) return vec2(0.0); continue; }
    float t1 = (f[k] - o[k]) / d[k], t2 = (f[k] + side - o[k]) / d[k];
    if (min(t1, t2) > a) { a = min(t1, t2); axis = k; }
    if (max(t1, t2) < b) { b = max(t1, t2); leaves = k; }
  }
  return vec2(a, b);
}
// A grid walk's start: the cell (of count a side, of side size from corner) the ray is over at s0, and the ray's distance to the next side across x
// and y (next) and between sides (delta).
ivec2 walkStart(vec3 o, vec3 d, vec2 corner, float size, int count, float s0, out vec2 next, out vec2 delta) {
  ivec2 c = clamp(ivec2(floor((o.xy + d.xy * s0 - corner) / size)), ivec2(0), ivec2(count - 1));
  next = vec2(NODEPTH);
  delta = vec2(NODEPTH);
  for (int k = 0; k < 2; k++) {
    if (d[k] == 0.0) continue;
    next[k] = (corner[k] + (float(c[k]) + (d[k] > 0.0 ? 1.0 : 0.0)) * size - o[k]) / d[k];
    delta[k] = size / abs(d[k]);
  }
  return c;
}
// What the opaque pass's depth says of a point (soundAt of view3d-water.js): -1 the eye sees through it, 1 it was drawn, 0 hidden or off the screen.
int soundAt(vec3 q) {
  vec3 qe = transpose(u_eyeToGrid) * (q - u_camLocal);
  bool onScreen;
  vec2 s = screenOf(qe, onScreen);
  if (!onScreen) return 0;
  float z = -qe.z, zs = depthAt(sceneDepth, (floor(min(s, 0.9999) * u_res) + 0.5) / u_res), thick = max(MARCH_THICKNESS, MARCH_THICKNESS_SHARE * z);
  return zs > z + thick ? -1 : zs < z - thick ? 0 : 1;
}
// One texel's solids, each [bottom, top] (those the coarse cell says the ray may meet, layers), met by the ray over [a, b], come in across axis: the nearer
// met, the water between two passed through; its entry s, layer and face (-1 through the top or bottom, 0 or 1 a side across x or y). Through the top
// (bottom) also where the ray starts inside, and where it comes in through a side within a texel's side of the top (bottom): a tilted top's steps of a few
// centimetres are not walls. A solid that is doubted (its colour's alpha: the share of its height kept where the screen cannot say, of 254 / 255) is not
// met where the screen shows the water: then again says how far along to ask next, which the texel walk does. No loop here: this is inlined where it is
// called, and drivers compile what it adds for seconds.
bool columnHit(vec3 o, vec3 d, ivec3 t, bvec2 layers, float size, float a, float b, int axis, out float s, out int face, out int layer, out float again) {
  again = NODEPTH;
  vec4 c = fieldColumnsAt(t);
  float dz = d.z == 0.0 ? 1.0e-9 : d.z;
  vec2 t1 = (c.ga - o.z) / dz, t2 = (c.rb - o.z) / dz, nearer = min(t1, t2), enter = max(nearer, a), leaves = min(max(t1, t2), b);
  bvec2 hit = bvec2(layers.x && c.r >= c.g && enter.x <= leaves.x, layers.y && c.b >= c.a && enter.y <= leaves.y);
  if (!any(hit)) return false;
  layer = hit.x && (!hit.y || enter.x <= enter.y) ? 0 : 1;
  vec2 solid = layer == 0 ? c.rg : c.ba;
  s = enter[layer];
  float z = o.z + d.z * s, kept = texelFetch(u_fieldTop, ivec2(t.x + t.z * int(u_field.w), t.y + layer * int(u_field.w)), 0).a;
  face = (axis == 0 || axis == 1) && !(nearer[layer] > a) && !(d.z < 0.0 ? z > solid.x - size : z < solid.y + size) ? axis : -1;
  if (kept > 254.5 / 255.0) return true;
  kept *= 255.0 / 254.0;
  float edge = layer == 0 ? mix(solid.x, solid.y, kept) : mix(solid.y, solid.x, kept);
  int says = soundAt(o + d * s);
  if (says > 0 || (says == 0 && (layer == 0 ? z >= edge : z <= edge))) return true;
  again = s + max((leaves[layer] - s) / float(DOUBT_STEPS), size);
  return false;
}
// One square's stretch [s0, s1]: its coarse cells (u_fieldCoarse), and the texels of those the ray's heights across them meet, for the first solids or
// the second: a ray in the water between them skips the cell.
bool walkSquare(vec3 o, vec3 d, int level, float s0, float s1, int axis, out float s, out ivec4 texel, out int face) {
  vec4 f = level == 0 ? u_field : u_fieldFar;
  int n = int(f.w), cells = n / FIELD_COARSE;
  float cellSize = f.z * float(FIELD_COARSE);
  vec2 next, delta;
  ivec2 c = walkStart(o, d, f.xy, cellSize, cells, s0, next, delta);
  ivec2 stepI = ivec2(d.x > 0.0 ? 1 : -1, d.y > 0.0 ? 1 : -1);
  float a = s0;
  s = s0;
  texel = ivec4(0);
  face = -1;
  for (int k = 0; k < FIELD_CELLS; k++) {
    float b = min(min(next.x, next.y), s1);
    vec4 range = texelFetch(u_fieldCoarse, ivec2(c.x + level * cells, c.y), 0) + u_fieldLo.w;
    float za = o.z + d.z * a, zb = o.z + d.z * b;
    bvec2 layers = bvec2(range.x >= range.y && max(za, zb) >= range.y && min(za, zb) <= range.x, range.z >= range.w && max(za, zb) >= range.w && min(za, zb) <= range.z);
    if (any(layers)) {
      vec2 fNext, fDelta;
      ivec2 e = walkStart(o, d, f.xy + vec2(c) * cellSize, f.z, FIELD_COARSE, a, fNext, fDelta);
      float fa = a;
      int fAxis = axis, layer;
      for (int m = 0; m < 4 * FIELD_COARSE; m++) {
        float fb = min(min(fNext.x, fNext.y), b);
        ivec3 t = ivec3(c * FIELD_COARSE + e, level);
        float again;
        if (columnHit(o, d, t, layers, f.z, fa, fb, fAxis, s, face, layer, again)) { texel = ivec4(t, layer); return true; }
        if (again <= fb) { fa = again; continue; }
        if (fb >= b) break;
        if (fNext.x < fNext.y) { e.x += stepI.x; fa = fNext.x; fNext.x += fDelta.x; fAxis = 0; }
        else { e.y += stepI.y; fa = fNext.y; fNext.y += fDelta.y; fAxis = 1; }
        if (e.x < 0 || e.y < 0 || e.x >= FIELD_COARSE || e.y >= FIELD_COARSE) break;
      }
    }
    if (b >= s1) return false;
    if (next.x < next.y) { c.x += stepI.x; a = next.x; next.x += delta.x; axis = 0; }
    else { c.y += stepI.y; a = next.y; next.y += delta.y; axis = 1; }
    if (c.x < 0 || c.y < 0 || c.x >= cells || c.y >= cells) return false;
  }
  return false;
}
#endif
// The hit's distance s, texel and face normal (outward: up through a top, down through a bottom; a side's the axis normal of the texel boundary
// crossed, which fieldColour turns to fieldNormal's: done once, for the hit shown), for a ray from the water at the grid height top: a field serves
// only its own plane (a tile's water mesh can hold surfaces at several heights). The fine square where the ray is over it, the coarse
// one before and after. Without FIELD (no field for this material's plane this frame) it meets nothing and the trace's code is left out: SwiftShader
// pays for code on every fragment even where a uniform skips it.
int traceField(vec3 o, vec3 d, float top, float end, out float s, out ivec4 texel, out vec3 normal) {
  s = 0.0;
  texel = ivec4(0);
  normal = vec3(0.0, 0.0, 1.0);
#ifndef FIELD
  return F_NONE;
#else
  if (!(u_field.z > 0.0) || abs(top - u_fieldLo.w) > FIELD_PLANE_TOLERANCE) return F_NONE;
  int axis;
  vec2 span = fieldSpan(o, d, end, axis);
  if (!(span.y > span.x)) return F_NONE;
  bool two = u_fieldFar.z > 0.0;
  int innerAxis = axis, innerOut;
  vec2 inner = squareSpan(o, d, u_field, span.x, span.y, innerAxis, innerOut);
  for (int k = 0; k < 3; k++) {
    int level = 1, pieceAxis = axis, pieceOut, face;
    vec2 piece;
    if (!two || !(inner.y > inner.x)) {
      if (k > 0) break;
      level = two ? 1 : 0;
      piece = two ? squareSpan(o, d, u_fieldFar, span.x, span.y, pieceAxis, pieceOut) : inner;
      if (!two) pieceAxis = innerAxis;
    } else if (k == 0) piece = squareSpan(o, d, u_fieldFar, span.x, inner.x, pieceAxis, pieceOut);
    else if (k == 1) { level = 0; piece = inner; pieceAxis = innerAxis; }
    else { pieceAxis = innerOut; piece = squareSpan(o, d, u_fieldFar, inner.y, span.y, pieceAxis, pieceOut); }
    if (!(piece.y > piece.x)) continue;
    if (walkSquare(o, d, level, piece.x, piece.y, pieceAxis, s, texel, face)) {
      normal = face < 0 ? vec3(0.0, 0.0, d.z < 0.0 ? 1.0 : -1.0) : vec3(face == 0 ? -sign(d.x) : 0.0, face == 1 ? -sign(d.y) : 0.0, 0.0);
      return F_HIT;
    }
  }
  return F_NONE;
#endif
}
// The colour a hit at q shows: the column's, seen from above, shaded in linear light by the face's light against the top's (structureShade); a side's
// normal is fieldNormal's, read below the top's and above the bottom's few centimetres of unevenness (as traceField of view3d-water.js).
// A side takes the opaque pass's colour where that pass drew this very point (sideSeen of view3d-water.js: the side's own baked light).
vec3 fieldColour(ivec4 t, vec3 normal, vec3 q) {
  if (normal.z == 0.0) {
    float size = t.z == 0 ? u_field.z : u_fieldFar.z;
    vec4 c = fieldColumnsAt(t.xyz);
    vec2 solid = t.w == 0 ? c.rg : c.ba;
    normal = fieldNormal(vec3(q.xy, max(min(q.z, solid.x - size), min(solid.y + size, q.z))), size, normal);
    vec3 qe = transpose(u_eyeToGrid) * (q - u_camLocal);
    bool onScreen;
    vec2 s = screenOf(qe, onScreen);
    if (onScreen) {
      vec2 st = (floor(min(s, 0.9999) * u_res) + 0.5) / u_res;
      vec4 drawn = textureLod(sceneColor, st, 0.0);
      float z = -qe.z, zs = depthAt(sceneDepth, st);
      float slant = max(abs(dot(normal, normalize(q - u_camLocal))), SIDE_SEEN_SLANT);
      if (drawn.a >= 254.5 / 255.0 && zs < NODEPTH * 0.5 && abs(zs - z) <= max(max(MARCH_THICKNESS, MARCH_THICKNESS_SHARE * z), SIDE_SEEN_TEXELS * size / slant))
        return drawn.rgb;
    }
  }
  vec3 light = texelFetch(u_lookTex, ivec2(1, w_lookAt(q)), 0).xyz;
  float k = min((SIDE_AMBIENT + (1.0 - SIDE_AMBIENT) * max(dot(normal, light), 0.0)) / (SIDE_AMBIENT + (1.0 - SIDE_AMBIENT) * max(light.z, 0.0)), 2.0);
  vec3 c = texelFetch(u_fieldTop, ivec2(t.x + t.z * int(u_field.w), t.y + t.w * int(u_field.w)), 0).rgb;
  return vec3(w_l2s(min(w_s2l(c.r) * k, 1.0)), w_l2s(min(w_s2l(c.g) * k, 1.0)), w_l2s(min(w_s2l(c.b) * k, 1.0)));
}
`}

${ocean ? `// Whether the region at the absolute region index holds a region (the ocean is not drawn there; its own water is).
bool occupied(vec2 region) {
  vec2 t = region - u_occOrigin;
  if (t.x < 0.0 || t.y < 0.0 || t.x >= ${OCCUPANCY_SIDE}.0 || t.y >= ${OCCUPANCY_SIDE}.0) return false;
  return texelFetch(u_occ, ivec2(t), 0).r > 0.5;
}
${flat ? '' : `${CAUSTIC_GAIN_GLSL}// oceanLooks of view3d-shelf.js (ADR 0098): the water looks the ocean is shaded with at p, the grid default's first, and near a region whose water stands at the
// ocean's level that region's at its nearest point, fading out over ${LOOK_METRES} m; their weights add up to 1. Returns how many; shore is the distance to such a region.
int oceanLooks(vec2 p, int voidLook, out int looks[3], out float weights[3], out float shore) {
  looks = int[3](voidLook, voidLook, voidLook);
  weights = float[3](0.0, 0.0, 0.0);
  shore = NODEPTH;
  int count = 1;
  float sum = 0.0;
  vec2 cell = floor(p / 256.0);
  for (int k = 0; k < 9; k++) {
    vec2 c = cell + vec2(float(k % 3 - 1), float(k / 3 - 1));
    vec4 r = columnAt(c);
    if (r.z < -1.5 || abs(r.y - u_oceanHeight) > ${f(LEVEL_STEP)}) continue;
    vec2 west = c * 256.0;
    float d = length(max(max(west - p, 0.0), p - (west + 256.0)));
    if (d >= ${f(LOOK_METRES)}) continue;
    int look = w_lookAt(vec3(clamp(p, west + 0.5, west + 255.5), u_oceanHeight));
    float weight = (1.0 - smoothstep(0.0, ${f(LOOK_METRES)}, d)) / (d * d + 0.01);
    int slot = -1;
    for (int q = 0; q < count; q++) if (looks[q] == look) slot = q;
    if (slot < 0) { if (count == 3) continue; slot = count++; looks[slot] = look; }
    weights[slot] += weight;
    sum += weight;
    shore = min(shore, d);
  }
  float share = shore < NODEPTH * 0.5 ? 1.0 - smoothstep(0.0, ${f(LOOK_METRES)}, shore) : 0.0;
  for (int q = 0; q < 3; q++) weights[q] *= sum > 0.0 ? share / sum : 0.0;
  weights[0] += 1.0 - share;
  return count;
}
`}// coastDistance of view3d-ocean.js: the distance in metres from p (camera-region-local) to the nearest region square among the nine cells around its cell
// (only those can be nearer than ${COAST_METRES} m), or NODEPTH when none is occupied.
float coastDistance(vec2 p) {
  vec2 cell = floor(p / 256.0);
  float best = NODEPTH;
  for (int j = -1; j <= 1; j++) {
    for (int i = -1; i <= 1; i++) {
      vec2 c = cell + vec2(float(i), float(j));
      if (!occupied(u_camRegion + c)) continue;
      vec2 west = c * 256.0;
      vec2 d = max(max(west - p, 0.0), p - (west + 256.0));
      best = min(best, length(d));
    }
  }
  return best;
}
` : ''}
void main() {
${ocean ? `  // The ocean: each pixel's ray meets the plane at the ocean's height; the view depth there is fragZ, and the fragment is that point of the
  // plane, seen from above, outside every region.
  vec3 ray = vec3(vNdc.x * u_tan.x, vNdc.y * u_tan.y, -1.0);
  vec3 rayGrid = u_eyeToGrid * ray;   // grid axes per unit of view depth
  if (!(u_camLocal.z > u_oceanHeight && rayGrid.z < 0.0)) discard;
  float fragZ = (u_oceanHeight - u_camLocal.z) / rayGrid.z;
  if (fragZ < u_nearFar.x || fragZ > u_nearFar.y) discard;
  float rn = u_nearFar.x, rf = u_nearFar.y;
  gl_FragDepth = clamp(u_reversed > 0.5 ? (rn * rf / fragZ - rn) / (rf - rn) : ((rf + rn) - 2.0 * rn * rf / fragZ) / (rf - rn) * 0.5 + 0.5, 0.0, 1.0);
  vec3 vEye = ray * fragZ;
  vec3 g = rayGrid * fragZ;
  float dist = length(g);
  vec3 v = g / max(dist, 1.0e-6);
  vec3 p = u_camLocal + g;
  vec2 uv = gl_FragCoord.xy / u_res;
${flat ? '  if (occupied(u_camRegion + floor(p.xy / 256.0))) discard;' : `  vec2 pixel = min(max(abs(dFdx(p.xy)), abs(dFdy(p.xy))), 4.0); // what a pixel covers of the plane (taken before the branch, as derivatives must be)
  if (occupied(u_camRegion + floor(p.xy / 256.0))) {
    // Inside a region its own water is drawn. Where that stands at the ocean's level the ocean still fills the pixel the line between them crosses, a hair
    // behind it, or neither would cover some of its pixels (ADR 0098: a dotted line of what lies under the water).
    vec2 side = 256.0 * floor(p.xy / 256.0 + 0.5) - p.xy; // to the nearest region lines
    bvec2 rim = lessThanEqual(abs(side), pixel);
    if (!any(rim)) discard;
    vec2 past = p.xy + side + sign(side) * 0.5; // just over them
    if (!(rim.x && !occupied(u_camRegion + floor(vec2(past.x, p.y) / 256.0)) || rim.y && !occupied(u_camRegion + floor(vec2(p.x, past.y) / 256.0)))) discard;
    vec4 own = columnAt(floor(p.xy / 256.0));
    if (own.z < -1.5 || abs(own.y - u_oceanHeight) > ${f(LEVEL_STEP)}) discard;
    float back = fragZ + 3.0 * depthTolerance(fragZ, u_nearFar, u_reversed);
    gl_FragDepth = clamp(u_reversed > 0.5 ? (rn * rf / back - rn) / (rf - rn) : ((rf + rn) - 2.0 * rn * rf / back) / (rf - rn) * 0.5 + 0.5, 0.0, 1.0);
  }`}
${flat ? '' : `  // What the opaque pass drew in front of the ocean stays: the ocean is not shaded (and writes nothing) behind it. Where the opaque pass covered the
  // pixel only in part (a silhouette: A's alpha is the covered share), the multisample resolve blended the clear colour into the uncovered share and
  // the resolved depth may be either side's; there the ocean, with nothing behind it, takes the uncovered share's place (bare), drawn at A's depth so
  // the depth test keeps it (the coast's bright dotted line was the clear colour, the sky's horizon, left in those pixels).
  float sceneRaw = texture(sceneDepth, uv).r;
  float sceneZ = depthOf(sceneRaw);
  vec4 sceneSeen = texture(sceneColor, uv);
  bool drawn = sceneZ < NODEPTH * 0.5;
  // A silhouette behind the ocean (an underwater wall's edge) is shaded through the water at its neighbours' depth, not left bare.
  if (!drawn) { float zs = silhouetteDepth(sceneDepth, sceneColor, uv, fragZ); if (zs < NODEPTH * 0.5) { sceneZ = zs; drawn = true; } }
  bool front = drawn && sceneZ < fragZ - depthTolerance(fragZ, u_nearFar, u_reversed);
  if (front && sceneSeen.a > 254.5 / 255.0) discard;
  if (front) { gl_FragDepth = sceneRaw; drawn = false; }
  bool bare = !drawn;
  float scene0 = drawn ? max(dist * (sceneZ / max(fragZ, 1.0e-6) - 1.0), 0.0) : NODEPTH;`}
` : `  vec3 g = u_eyeToGrid * vEye;   // eye to fragment, grid axes
  float dist = length(g);
  vec3 v = g / max(dist, 1.0e-6);
  vec3 p = u_camLocal + g;
  float fragZ = -vEye.z;
  vec2 uv = gl_FragCoord.xy / u_res;
`}#ifdef PANE
  // The pane's face (a vertical quad on a region edge): the normal of the drawn face from the screen derivatives, levelled, snapped to the edge's axis
  // and turned to the eye (taken before any branch, as derivatives must be).
  vec3 across = cross(dFdx(g), dFdy(g));
  vec3 face = abs(across.x) >= abs(across.y) ? vec3(across.x >= 0.0 ? 1.0 : -1.0, 0.0, 0.0) : vec3(0.0, across.y >= 0.0 ? 1.0 : -1.0, 0.0);
  if (dot(face, v) > 0.0) face = -face;
#endif
  // The position's screen derivatives, for the wave reads at a ray's exit from the top plane (taken here, in uniform control flow).
  vec2 gx = dFdx(p.xy), gy = dFdy(p.xy);
${ocean ? '' : `  // What the opaque pass drew in front of the water (a bank, a post) stays: the engine set this target's depth to the opaque depth pushed back by
  // depthTolerance, so the hardware depth test drops those fragments before they are shaded (this shader kills no fragment, which would stop that).
  // Where the 24-bit buffer's quantisation still lets through a fragment lying farther behind than that, A's colour passes through.
  float sceneZ = depthOf(texture(sceneDepth, uv).r);
  bool drawn = sceneZ < NODEPTH * 0.5;
  if (drawn && sceneZ < fragZ - depthTolerance(fragZ, u_nearFar, u_reversed)) { fragColor = vec4(texture(sceneColor, uv).rgb, 1.0); return; }
  float scene0 = drawn ? max(dist * (sceneZ / max(fragZ, 1.0e-6) - 1.0), 0.0) : NODEPTH;`}
  vec3 q = p + v * PANE_STEP;
  int voidLook = int(u_void + 0.5);
${ocean || pane ? '' : `  // A surface's look is that of its own column also on the last centimetres before the tile's edge, from where the step along the ray lands
  // in the next (ADR 0098).
  if (u_tile.z > 0.0) q.xy = clamp(q.xy, u_tile.xy + 0.5, u_tile.xy + u_tile.z - 0.5);
`}  int look = ${ocean ? 'voidLook' : 'w_lookAt(q)'};
${ocean && !flat ? `  float coast = coastDistance(p.xy);
  // Past the regions' reach the grid default's look alone.
  int looks[3], lookCount = 1;
  float weights[3], shore = NODEPTH;
  looks[0] = voidLook;
  weights[0] = 1.0;
  if (coast < ${f(LOOK_METRES)}) lookCount = oceanLooks(p.xy, voidLook, looks, weights, shore);
  vec2 leans = vec2(0.0);
  for (int s = 0; s < lookCount; s++) leans += weights[s] * vec2(w_water(looks[s], 2).a, w_water(looks[s], 3).a);
` : '  vec4 t0 = w_water(look, 0), t1 = w_water(look, 1), t2 = w_water(look, 2), t3 = w_water(look, 3);'}
#ifdef PANE
  float top = max(waterOf(columnAt(floor(q.xy / 256.0))), p.z);
  vec3 normal = face;
#else
${ocean ? `  // The ripple strength falls from 1 at a region's edge to 0 at ${COAST_METRES} m (OceanRing.Weight), and the waves flatten with it to FAR_RIPPLE (the open sea
  // keeps a faint ripple).
${flat ? '  float coast = coastDistance(p.xy);\n' : ''}  float ripple = coast >= NODEPTH * 0.5 ? 0.0 : 1.0 - smoothstep(0.0, ${COAST_METRES}.0, coast);
  if (u_oceanMode > 0.5) { fragColor = vec4(ripple, min(coast / ${COAST_METRES}.0, 1.0), coast < NODEPTH * 0.5 ? 1.0 : 0.0, 1.0); return; }
  float keep = ${f(FAR_RIPPLE)} + ${f(1 - FAR_RIPPLE)} * ripple;
  float depth = ${f(OCEAN_DEPTH)}, lit = 1.0;
  vec3 r1 = w_wave(p.xy, u_layer0, vec2(${LAYERS[0][0]}, ${LAYERS[0][1]}));
  vec3 r2 = w_wave(p.xy, u_layer1, vec2(${LAYERS[1][0]}, ${LAYERS[1][1]}));
  vec3 r3 = w_wave(p.xy, u_layer2, vec2(${LAYERS[2][0]}, ${LAYERS[2][1]}));
  vec3 w1 = flatten(r1, keep), w2 = flatten(r2, keep), w3 = flatten(r3, keep);
  float top = u_oceanHeight;
` : `  float code = texture(u_propTex, vUv).r;
  float depth = bedRange() * code * code, lit = clamp(dot(texture(u_shareTex, vUv), u_litMask), 0.0, 1.0);
  vec3 w1 = w_wave(p.xy, u_layer0, vec2(${LAYERS[0][0]}, ${LAYERS[0][1]}));
  vec3 w2 = w_wave(p.xy, u_layer1, vec2(${LAYERS[1][0]}, ${LAYERS[1][1]}));
  vec3 w3 = w_wave(p.xy, u_layer2, vec2(${LAYERS[2][0]}, ${LAYERS[2][1]}));
  vec3 r1 = w1, r2 = w2, r3 = w3;
  float top = p.z;
`}  vec3 wavef = (w1 + w2 * 0.4 + w3 * 0.6) * 0.5;
  vec3 n = normalize(vec3(${ocean && !flat ? 'wavef.x * leans.x, wavef.y * leans.y' : 'wavef.x * t2.a, wavef.y * t3.a'}, wavef.z));
  vec3 normal = n;
#endif
${flat ? `  // Drawn flat into the opaque pass (the water pass is off): bottomless water's own deep colour, nothing behind it and no surface terms.
  float lw = MAX_PATH;
  vec3 fogLinear = vec3(w_s2l(t0.r), w_s2l(t0.g), w_s2l(t0.b));
  float kd = t0.a, ks = 1.0 / max(t1.x, 0.3);
  float inScatter = pow(min(kd / (kd + ks) * (1.0 - pow(0.98, (kd + ks) * lw)), 1.0), 1.0 / 1.7);
  float through = pow(0.98, lw * kd);
  vec3 extra = fogLinear * inScatter;
  vec3 behind = vec3(0.0);
  if (u_mode > 1.5) { fragColor = vec4(1.0, 1.0, 1.0, 1.0); return; }
` : `  // The followed path (followWater of view3d-water.js): the view ray bent by Snell's law at the interface (refractedRay) and marched
  // through the opaque depth to its first true hit; the unbent ray where that hit lies above the water's top plane for a descending ray, where the
  // march leaves the screen or finds no true hit for a descending ray, where the bent ray gains too little depth, or with u_refract 0. Then its walk
  // through the water (pathInWater): leaving through the top plane it is bent again into the air (leaveWater: what the ray in the air meets, else the
  // sky along it) or, beyond the critical angle, totally reflected and walked on inside the water; leaving through an open face over the void it
  // meets the ocean where it descends onto it (oceanSeen).
  // In the water the ray reads the refraction source (refrColor, refrDepth: the opaque scene clipped at the water's plane, view3d-planes.js), so
  // nothing standing above the water (a plank, a bank) can be met or hide what lies under it; out of the water (the second bend into the air) it
  // reads A. The unbent ray's scene distance is the source's too.
  float zW = depthAt(refrDepth, uv);
  if (!(zW < NODEPTH * 0.5)) zW = silhouetteDepth(refrDepth, refrColor, uv, fragZ); // a silhouette behind the water
  bool drawnW = zW < NODEPTH * 0.5${ocean ? ' && !front' : ''};
  float sceneW0 = drawnW ? max(dist * (zW / max(fragZ, 1.0e-6) - 1.0), 0.0) : NODEPTH;
  // REFRACT is defined only while refraction is on (compiled out, the unused march still cost SwiftShader about 15 % of a frame).
#ifdef REFRACT
${ocean ? `  // The ocean bends where its plane has a clipped source (?refractionPlanes) and, without one, near land: within OCEAN_BEND_NEAR m of a
  // region fully, fading out at ${COAST_METRES} m, marching A with the hits above its plane refused (the unbent ray there). Farther out nothing lies under it.
  float refrShare = u_refrOn > 0.0 ? u_refrOn : coast >= NODEPTH * 0.5 ? 0.0 : 1.0 - smoothstep(${f(OCEAN_BEND_NEAR)}, ${f(OCEAN_BEND_FAR)}, coast);
  bool on = u_refract > 0.0 && refrShare > 0.0;` : `  // A region's water bends where its tile has a bed, tracing the bed and its plane's structure field.
  bool on = u_refract > 0.0 && u_tile.z > 0.0;`}
#else
  const bool on = false;
${ocean ? `  const float refrShare = 0.0; // the bent branch below names it, so it must be declared with refraction off too
` : ''}#endif
  bool airSample = false;
  vec3 dir = v;
  float scene = sceneW0;
  vec2 at = uv;
  // Where the bed shows: its colour is the tile's drape at bedXY, not a pixel of the scene.
  bool fromBed = false;
${ocean ? '  float faded = 1.0; // the share of what the ray meets that shows; the rest is the bottomless water\n' : ''}  vec2 bedXY = p.xy;
  float bedShare = 1.0;
  bool bedUnknown = false;
  bool followed = false; // the ray's whole path to the bed is known (past the tile's edge): it is not walked through the columns
  // Where a structure shows: the field's colour at fieldAt, shaded by the face's normal fieldN, at the grid point fieldQ.
  bool fromField = false;
  ivec4 fieldAt = ivec4(0);
  vec3 fieldN = vec3(0.0, 0.0, 1.0), fieldQ = p;
  if (on) {
#ifdef PANE
    vec3 bentAt = normal;
#else
    vec3 bentAt = normalize(vec3(normal.xy * REFRACT_SLOPE, normal.z));
#endif
    if (!(dot(v, bentAt) < -1.0e-3)) bentAt = UNBENT;
    float c = -dot(v, bentAt), eta = 1.0 / IOR;
    vec3 t = v * eta + bentAt * (eta * c - sqrt(max(1.0 - eta * eta * (1.0 - c * c), 0.0)));
    vec3 tEye = transpose(u_eyeToGrid) * t;
    float rate = -tEye.z;
    bool traced = false;
${ocean ? '' : `    // bedRay of view3d-water.js: the bent ray traced against the tile's bed and the plane's structure field, the nearer taken; where
    // the bed's trace leaves the tile first, the edge fade.
    if (u_tile.z > 0.0) {
      float bS = 0.0, fS = 0.0, sS;
      vec3 bQ = p, fQ = p, sN;
      ivec4 sT;
      float limit = bedLimit(p, t, top);
      int bKind = B_NONE, fKind = B_NONE, turns = 1;
      // First to the tile's edge, then, where the ray leaves the tile, on past it as pastEdge says: one loop, so the trace is in the shader once here.
      for (int turn = 0; turn < turns; turn++) {
        float metAt;
        vec3 met;
        int kind = traceBed(p, t, top, limit, turn == 0, metAt, met);
        if (turn == 1) { fKind = kind; fS = metAt; fQ = met; break; }
        bKind = kind;
        bS = metAt;
        bQ = met;
        if (kind != B_EXIT) break;
        // What lies across the side the ray leaves through (pastEdge), half a metre on.
        bool alongX = leaveAt(p.x, t.x, u_tile.x, u_tile.x + u_tile.z) < leaveAt(p.y, t.y, u_tile.y, u_tile.y + u_tile.z);
        vec4 across = columnAt(floor((bQ.xy + 0.5 * (alongX ? vec2(sign(t.x), 0.0) : vec2(0.0, sign(t.y)))) / 256.0));
        float beside = waterOf(across), facing = alongX ? t.x : t.y;
        if (beside > -NODEPTH * 0.5) {
          bool region = across.z > -1.5;
          if (!region && abs(top - beside) <= ${f(LEVEL_STEP)}) { bedPast = PAST_SHELF; limit += ${f(SHELF_SLOPE * (SHELF_METRES - SHELF_EASE / 2))} / max(-t.z, 1.0e-3); }
          else if (u_depthRange <= ${f(MIRROR_DEPTH)} && top - beside > ${f(LEVEL_STEP)} && bQ.z > beside && 1.0 - IOR * IOR * (1.0 - facing * facing) < 0.0) bedPast = PAST_MIRROR;
          else if (!region) bedPast = PAST_OPEN;
        }
        if (bedPast != PAST_OPEN) turns = 2;
      }
      // A bed of unknown depth (a tile written before depth ranges were stated): the unbent ray, as with refraction off, its exit from the water included.
      if (bKind == B_UNKNOWN || fKind == B_UNKNOWN) { traced = true; bedUnknown = true; }
      // The plane's structure field, traced to the bed's hit (read on past the tile's edge where the trace leaves it), the nearer winning.
      else if (traceField(p, t, top, bKind == B_HIT || bedPast == PAST_MIRROR ? bS : fKind == B_HIT ? fS : limit, sS, sT, sN) == F_HIT) {
        traced = true;
        dir = t;
        scene = sS;
        fromField = true;
        fieldAt = sT;
        fieldN = sN;
        fieldQ = p + t * sS;
      } else if (bKind != B_EXIT) {
        traced = true;
        dir = t;
        scene = bKind == B_HIT ? bS : NODEPTH;
        fromBed = bKind == B_HIT;
        bedXY = bQ.xy;
      } else if (bedPast == PAST_SHELF || bedPast == PAST_MIRROR) {
        // On over the shelf (nothing met: the deep colour), or back into the tile from the open face, whose whole path lies in the water.
        traced = true;
        dir = t;
        fromBed = fKind == B_HIT;
        followed = fromBed || bedPast == PAST_MIRROR;
        scene = fromBed ? fS : NODEPTH;
        bedXY = bedPast == PAST_MIRROR ? foldedIn(fQ.xy) : fQ.xy;
      } else {
        // The edge fade (bedRay's 'edge'): the bed read on past the tile's edge, the bend's share falling to the unbent ray EXIT_FADE metres beyond it.
        traced = true;
        float share = fKind == B_HIT ? exitShare(fQ) : 0.0;
        if (share > 0.0) {
          dir = normalize(mix(v, t, share));
          scene = drawnW ? mix(sceneW0, fS, share) : fS;
          fromBed = true;
          bedShare = drawnW ? share : 1.0; // with nothing drawn behind, the bed alone: the clear colour (the sky's) is not in the water
          bedXY = clamp(fQ.xy, u_tile.xy, u_tile.xy + u_tile.z);
        }
      }
    }
`}${ocean ? `    if (!traced && rate >= MIN_FORWARD) {
      float span = MARCH_REACH * (drawnW ? sceneW0 * dot(v, bentAt) / dot(t, bentAt) : dist);
      if (t.z > 0.0) span = min(span, max((top - p.z) / t.z, 0.0));
      vec2 hitAt, crossAt;
      float hitZ, cross;
      // Near a shore at the ocean's level (ADR 0098) the ray stays bent up to the screen's edge and past it: there it meets a floor as high as what is drawn at the
      // screen's nearest pixel to the hit, which goes over into the hit at the edge itself.
      bool shoal = shore < ${f(SHELF_METRES)} && drawnW && t.z < -0.1;
      int m = marchWith(refrDepth, vEye, fragZ, tEye, rate, span, MARCH_STEPS, OCEAN_REFINE, hitAt, hitZ, cross, crossAt);
      if (m == M_HIT) {
        if (!(t.z < 0.0 && heightAt(hitAt, hitZ) > top + planeTolerance(hitZ))) {
          // The bend's share (the reference's share times its fade): eased with the plane's source, and faded out toward the screen's edge, where the
          // march would soon leave the screen, so the view slides to the unbent ray instead of switching to it.
          float w = refrShare * (shoal ? 1.0 : edgeFade(crossAt));
          vec3 shownEye = normalize(mix(normalize(vEye), normalize(vEye + tEye * cross), w));
          bool onShown;
          at = screenOf(shownEye, onShown);
          dir = normalize(mix(v, t, w));
          scene = drawnW ? mix(sceneW0, cross, w) : cross;
          if (!drawnW) {
            // Nothing drawn along the unbent ray to slide to (its pixel holds the clear colour, the sky's): what the bent ray meets fades out instead.
            dir = t;
            at = crossAt;
            faded = w;
          }
        }
      } else if (m == M_OFFSCREEN && shoal) {
        cross = max(sceneW0 * v.z / t.z, 0.0);
        vec2 rim = 0.5 / u_res;
        for (int k = 0; k < 4; k++) {
          bool onRim;
          crossAt = clamp(screenOf(vEye + tEye * cross, onRim), rim, 1.0 - rim);
          hitZ = depthAt(refrDepth, crossAt);
          if (!(hitZ < NODEPTH * 0.5)) break;
          cross = clamp((heightAt(crossAt, hitZ) - p.z) / t.z, 0.0, 2.0 * span);
        }
        if (hitZ < NODEPTH * 0.5) {
          dir = normalize(mix(v, t, refrShare));
          scene = mix(sceneW0, cross, refrShare);
          at = mix(uv, crossAt, refrShare);
        }
      }
      else if (m == M_NOTHING || (m == M_LOST && t.z > 0.0)) { dir = normalize(mix(v, t, refrShare)); scene = NODEPTH; at = mix(uv, hitAt, refrShare); }
    }
` : ''}  }
  bool seen, sky;
  int exitKind;
  float l = pathInWater(p, dir, top, scene, seen, sky, exitKind);
  if (followed) { l = scene; exitKind = X_SCENE; }
  float path = l, shownAt = 0.0;
  vec3 shownDir = dir;
  int shows;
  // Where the ray leaves the water into the air (through the top, or a pane's face), its leg beyond, from where it leaves to what it meets
  // (airLeg metres; NODEPTH: the sky), is hazed as the haze pass would haze it from there; the haze pass hazes the eye's stretch to the water, so no
  // stretch is hazed twice. airLeg < 0: the ray does not leave into the air.
  vec3 airFrom = p, airDir = dir;
  float airLeg = -1.0;
  if (exitKind != X_TOP) {
    shows = beyondOf(p, dist, dir, exitKind, l, scene, shownAt);
    if (exitKind == X_FACE && shows != SHOW_NONE) {
      airFrom = p + dir * l;
      airLeg = shows == SHOW_SEA ? shownAt - dist - l : shows == SHOW_SAMPLE ? scene - l : NODEPTH;
    }
  }
  else if (!on || bedUnknown) {
    shows = scene < NODEPTH * 0.5 ? SHOW_SAMPLE : SHOW_SKY;
    airSample = true;
    airFrom = p + dir * l;
    airLeg = shows == SHOW_SAMPLE ? scene - l : NODEPTH;
  }
  else {
    // The second bend (leaveWater): Snell's law from the water into the air at the surface's normal where the ray leaves, or total reflection.
    vec3 e = p + dir * l, er = e - u_camLocal;
    vec3 up = exitNormalAt(e, ${ocean ? 'voidLook' : 'w_lookAt(e)'}, gx * ((dist + l) / max(dist, 1.0e-3)), gy * ((dist + l) / max(dist, 1.0e-3)));
    float c2 = dot(dir, up);
    if (!(c2 > 1.0e-3)) { up = vec3(0.0, 0.0, 1.0); c2 = dir.z; }
    float k2 = 1.0 - IOR * IOR * (1.0 - c2 * c2);
    bool reflected = k2 < 0.0;
    vec3 b = dir * IOR + up * (sqrt(max(k2, 0.0)) - IOR * c2);
    if (reflected) { b = dir - up * (2.0 * c2); if (!(b.z < 0.0)) b = vec3(dir.xy, -dir.z); }
    shownDir = b;
    vec3 erEye = transpose(u_eyeToGrid) * er, bEye = transpose(u_eyeToGrid) * b;
    float ez = -erEye.z, brate = -bEye.z;
    bool onE;
    vec2 eAt = screenOf(erEye, onE);
    // Into the air the ray reads A (what stands above the water); totally reflected, it stays in the water and reads the refraction source.
    float eZ = onE ? (reflected ? depthAt(refrDepth, eAt) : depthAt(sceneDepth, eAt)) : NODEPTH;
    float reach = MARCH_REACH * (eZ < NODEPTH * 0.5 && eZ > ez && brate > 0.0 ? (eZ - ez) / brate : length(er));
    vec2 hitAt = eAt, crossAt = eAt;
    float hitZ = NODEPTH, cross = 0.0;
    int m = M_OFF;
    if (brate >= MIN_FORWARD) {
      if (reflected) m = marchRay(refrDepth, erEye, ez, bEye, brate, reach, hitAt, hitZ, cross, crossAt);
      else m = marchRay(sceneDepth, erEye, ez, bEye, brate, reach, hitAt, hitZ, cross, crossAt);
    }
    float qz = m == M_HIT ? heightAt(hitAt, hitZ) : 0.0;
    if (!reflected) {
      // Into the air: what the bent ray meets above the water, else the sky along it.
      bool hit = m == M_HIT && !(qz < e.z - planeTolerance(hitZ));
      shows = hit ? SHOW_SAMPLE : SHOW_SKY;
      airSample = true;
      fromBed = false;
      if (hit) at = crossAt;
      airFrom = e;
      airDir = b;
      airLeg = hit ? cross : NODEPTH;
    } else {
      // Totally reflected: on inside the water from the top plane, to what the march meets under the plane, a side exit, or the deep colour.
      bool hit = m == M_HIT && !(qz > e.z + planeTolerance(hitZ));
      float along = hit ? cross : NODEPTH;
      fromBed = false;
${ocean ? '' : `      // With the bed the reflected ray is traced against it too: the bed's hit unless a structure stands nearer.
      if (u_tile.z > 0.0) {
        float b2S, s2;
        vec3 b2Q, n2;
        ivec4 t2;
        bedPast = PAST_EDGE;
        int b2 = traceBed(e, b, top, bedLimit(e, b, top), true, b2S, b2Q);
        // The structure field first, then the bed; the march stands only where the bed's trace leaves the tile.
        if (traceField(e, b, top, b2 == B_HIT ? b2S : bedLimit(e, b, top), s2, t2, n2) == F_HIT) {
          hit = false;
          along = s2;
          fromField = true;
          fieldAt = t2;
          fieldN = n2;
          fieldQ = e + b * s2;
        } else if (b2 != B_EXIT && b2 != B_UNKNOWN) {
          hit = false;
          along = b2 == B_HIT ? b2S : NODEPTH;
          fromBed = b2 == B_HIT;
          bedXY = b2Q.xy;
        }
      }
`}      bool seen2, sky2;
      int exit2;
      float l2 = pathInWater(e, b, e.z, along, seen2, sky2, exit2);
      if (hit) at = crossAt;
      shows = beyondOf(e, dist + l, b, exit2, l2, along, shownAt);
      path = l + l2;
      if (exit2 == X_FACE && shows != SHOW_NONE) {
        airFrom = e + b * l2;
        airDir = b;
        airLeg = shows == SHOW_SEA ? shownAt - dist - l - l2 : shows == SHOW_SAMPLE ? along - l2 : NODEPTH;
      }
    }
  }
  seen = shows != SHOW_NONE;
  float lw = seen ? clamp(path, MIN_THICKNESS, MAX_PATH) : MAX_PATH;
${ocean ? '' : FOG}  // Where what is seen under the water is a pixel the opaque pass covered only in part, its covered share is shaded through the water with its own
  // colour (the clear colour taken out), and the rest of the pixel as water with nothing behind; the two are mixed by the covered share below.
  vec4 sampled = airSample ? texture(sceneColor, at) : texture(refrColor, at);
  float cover = shows == SHOW_SAMPLE && !airSample && partlyCovered(sampled.a) ? sampled.a : 1.0;
${ocean ? '  cover *= faded;\n' : ''}  vec3 behind = shows == SHOW_SKY ? w_skyOf(shownDir) : shows == SHOW_SEA ? oceanSeen(voidLook, shownDir, shownAt)
    : cover < 1.0 ? coveredColour(sampled) : sampled.rgb;
${ocean ? '' : `  // The bed seen: the tile's drape at the hit, read with the fragment's own footprint grown along the path.
  if (shows == SHOW_SAMPLE && fromBed) {
    float grow = (dist + path) / max(dist, 1.0e-3) / u_tile.z;
#ifdef PANE
    float foot = max(length(gx), length(gy)) * grow;
    vec3 bedSeen = textureGrad(u_bedTex, bedUv(foldedIn(bedXY)), vec2(foot, 0.0), vec2(0.0, foot)).rgb;
#else
    vec3 bedSeen = textureGrad(u_bedTex, bedUv(foldedIn(bedXY)), vec2(gx.x, -gx.y) * grow, vec2(gy.x, -gy.y) * grow).rgb;
#endif
    if (bedPast == PAST_SHELF) bedSeen *= 1.0 - smoothstep(0.0, ${f(SHELF_METRES)}, length(outsideOf(bedXY)));
    behind = mix(behind, bedSeen, bedShare);
    cover = 1.0;
  }
  // A structure seen: the field's colour at the hit, shaded by its face.
  if (shows == SHOW_SAMPLE && fromField) {
    behind = fieldColour(fieldAt, fieldN, fieldQ);
    cover = 1.0;
  }
#ifdef CAUSTICS
  // The bed caustics. At a bed hit the gain k from the waves over x_s, faded by the share of the sunlight reaching the bed unscattered
  // (k' = 1 + (k - 1) 0.98^(kd L_s), the bed's own look), scales the bed's light by 1 + (k' - 1) f (f the bake's sun share), in linear
  // light (through), by the bed's share of what is seen.
  bool causticHit = shows == SHOW_SAMPLE && fromBed;
  float causticK = 1.0, causticFade = 0.0, sunShare = 0.0;
  if (causticHit) {
    float bedDepth = bedDepthAt(bedXY), sunPath;
    sunShare = clamp(dot(textureLod(u_shareTex, bedUv(bedXY), 0.0), u_sunMask), 0.0, 1.0);
    int bedLook = w_lookAt(vec3(bedXY, top - bedDepth));
    float causticFoot = max(length(gx), length(gy)) * (dist + path) / max(dist, 1.0e-3);
    causticK = w_causticGain(bedXY, bedDepth, w_water(bedLook, 1).xyz, vec2(w_water(bedLook, 2).a, w_water(bedLook, 3).a), causticFoot, sunPath);
    causticFade = pow(0.98, max(w_water(bedLook, 0).a, 0.0) * sunPath);
  }
  float causticKp = 1.0 + (causticK - 1.0) * causticFade;
  float caustic = 1.0 + (causticKp - 1.0) * sunShare * bedShare;
  if (u_mode > 5.5) { fragColor = vec4(causticKp / 4.0, sunShare, causticFade, 1.0); return; }
#else
  if (u_mode > 5.5) { fragColor = vec4(0.25, 0.0, 0.0, 1.0); return; }
#endif
`}
#ifdef PANE
  // An open face of the water held by an invisible wall: a flat interface with the Fresnel reflection of the sky, a faint sun specular and the
  // meniscus line along the top edge; no waves (owner).
  float depth = 0.0, lit = 0.0;
  float fr = min(w_fresnel(-dot(v, face)), PANE_REFLECT_CAP);
  vec3 glint = w_punctual(face, -v, t1.xyz, t2.rgb, t1.w) * t3.rgb * (PANE_GLINT * u_sun);
  vec3 rf = reflect(v, face);
  float footprint = 2.0 * fragZ * u_tan.y / u_res.y;
  float m = MENISCUS * (1.0 - smoothstep(0.0, max(MENISCUS_WIDTH, MENISCUS_PIXELS * footprint), top - p.z));
  vec3 lipNormal = normalize(face + vec3(0.0, 0.0, 1.0));
  vec3 rl = reflect(v, lipNormal);
  vec4 mirrorSeen = vec4(0.0), lip = vec4(0.0);
  float mirrorAlong = 0.0, lipAlong = 0.0, mirrorShare = 0.0;
#ifdef MIRROR
  // On the best and full tiers a pane in a plane with a mirror of its own reads it where it shows the pane's reflection (exact: the face is
  // the mirror's plane), and the meniscus reads it along its own reflected ray. Elsewhere where the reflected ray climbs into what the
  // mirror of the pane's water holds, that replaces the sky.
  int slot = paneSlot(p, face);
  if (slot >= 0) {
    mirrorShare = u_panePlane[slot].w;
    mirrorSeen = paneRead(slot, paneMirrorEye(p, u_panePlane[slot]), dist, mirrorAlong);
    if (m > 0.0) lip = paneRead(slot, paneMirrorDir(rl, u_panePlane[slot]), dist, lipAlong);
  } else if (u_paneMirror < 0.5 && u_mirrorOn > 0.0) {
    mirrorShare = u_mirrorOn;
    mirrorSeen = mirrorToward(p, rf, dist, mirrorAlong);
    if (m > 0.0) lip = mirrorToward(p, rl, dist, lipAlong);
  }
#endif
  // The sky and what the mirror shows, hazed over the reflected leg (the haze pass hazes the leg from the eye to the pane).
  vec3 Tn, An, Tf, Af;
  WALKS(rf, legEyeDir(rf, face))
  vec3 faceSky = legHazed(w_radiance(voidLook, rf), Tf, Af, voidLook);
  if (mirrorSeen.a > 0.0) {
    int seenLook = w_lookAt(p + rf * mirrorAlong);
    faceSky = mix(faceSky, legHazed(w_linearOf(seenLook, mirrorSeen.rgb), Tn, An, seenLook), mirrorSeen.a * mirrorShare);
  }
  // The meniscus (a line a few pixels high) takes the face's leg: one walk a fragment, which keeps the shader's size and SwiftShader's cost down.
  vec3 lipSky = vec3(0.0);
  if (m > 0.0) {
    lipSky = legHazed(w_radiance(voidLook, rl), Tf, Af, voidLook);
    if (lip.a > 0.0) {
      int lipLook = w_lookAt(p + rl * lipAlong);
      lipSky = mix(lipSky, legHazed(w_linearOf(lipLook, lip.rgb), Tn, An, lipLook), lip.a * mirrorShare);
    }
  }
  // Mode 5 ('legs') as for the surfaces below, along the face's reflected ray; mode 4 ('mirror'): red the mirror's share in the
  // reflection, green the reflected stretch / 256 m, blue the plane's share of the mirror.
  if (u_mode > 4.5) { fragColor = vec4(Tn.r, Tf.r, clamp(Af.g, 0.0, 1.0), 1.0); return; }
  if (u_mode > 3.5) { fragColor = vec4(mirrorSeen.a * mirrorShare, min(mirrorAlong / 256.0, 1.0), mirrorShare, 1.0); return; }
  if (u_mode > 2.5) { fragColor = vec4(min(max(glint.r, max(glint.g, glint.b)), 1.0), 0.0, 0.0, 1.0); return; }
  vec3 extra = fogLinear * (inScatter * (1.0 - fr)) + faceSky * fr + glint;
  float through = transmittance * (1.0 - fr);
  float fogShare = 1.0 - fr;
  if (m > 0.0) {
    extra = extra * (1.0 - m) + lipSky * m;
    through *= 1.0 - m;
    fogShare *= 1.0 - m;
  }
#else
  vec3 rs = reflect(v, n), rLeg = rs;
  vec4 mirrorSeen = vec4(0.0);
  float mirrorAlong = 0.0;
#ifdef MIRROR
  // What stands above the water (terrain, structures) is reflected from the mirror of this water's plane in place of the sky, along the
  // reflected ray about the wave normal (its tilt scaled by MIRROR_WAVE), weighted by the same Fresnel terms as the sky.
  if (u_mirrorOn > 0.0) {
    vec3 r = reflect(v, normalize(vec3(n.xy * MIRROR_WAVE, n.z)));
    if (!(r.z > 0.0)) r = vec3(v.xy, -v.z);
    mirrorSeen = mirrorAt(p, r, dist, mirrorAlong);
    rLeg = r;
  }
#endif
  // The sky and what the mirror shows are hazed over the reflected leg, from the water to what it reflects (the haze pass hazes the leg
  // from the eye to the water).
  vec3 Tn, An, Tf, Af;
  legWalk(p, rLeg, mirrorSeen.a > 0.0 ? mirrorAlong : NODEPTH, NODEPTH, legEyeDir(rLeg, vec3(0.0, 0.0, 1.0)), Tn, An, Tf, Af);
  vec3 radiance = legHazed(w_radiance(voidLook, rs), Tf, Af, voidLook);
  if (mirrorSeen.a > 0.0) {
    int seenLook = w_lookAt(p + rLeg * mirrorAlong);
    radiance = mix(radiance, legHazed(w_linearOf(seenLook, mirrorSeen.rgb), Tn, An, seenLook), mirrorSeen.a * MIRROR_SHARE);
  }
  // Mode 5 ('legs'): red the reflected leg's transmittance to what the mirror shows (the whole leg's where it shows nothing), green the
  // whole leg's (to the sky), blue the whole leg's in-scatter (green channel, to 1).
  if (u_mode > 4.5) { fragColor = vec4(Tn.r, Tf.r, clamp(Af.g, 0.0, 1.0), 1.0); return; }
  // Mode 4 ('mirror'): red the mirror's share in the reflection, green the reflected stretch / 256 m, blue the plane's share of the mirror.
  if (u_mode > 3.5) { fragColor = vec4(mirrorSeen.a * MIRROR_SHARE, min(mirrorAlong / 256.0, 1.0), MIRROR_SHARE, 1.0); return; }
${ocean ? `  // The bed caustics on what the ocean shows of the ground and the shelf beside a region at its level (ADR 0098), as that region's own water shows them; the
  // bed's sun share is not known here and taken as 1.
  float caustic = 1.0;
#ifdef CAUSTICS
  if (shows == SHOW_SAMPLE && exitKind == X_SCENE && shore < ${f(SHELF_METRES)}) {
    vec3 x = p + dir * path;
    int bedLook = w_lookAt(x);
    float sunPath, foot = max(length(gx), length(gy)) * (dist + path) / max(dist, 1.0e-3);
    float gain = w_causticGain(x.xy, top - x.z, w_water(bedLook, 1).xyz, vec2(w_water(bedLook, 2).a, w_water(bedLook, 3).a), foot, sunPath);
    caustic = 1.0 + (gain - 1.0) * pow(0.98, max(w_water(bedLook, 0).a, 0.0) * sunPath);
  }
#endif
  // The rest is shaded once for each look the ocean has here and mixed by their weights, so at a region's edge it is that region's water.
  vec3 mixed = vec3(0.0);
  for (int s = 0; s < lookCount; s++) {
  look = looks[s];
  vec4 t0 = w_water(look, 0), t1 = w_water(look, 1), t2 = w_water(look, 2), t3 = w_water(look, 3);
${FOG}` : ''}  float g1 = w_reflectAt(look, dot(v, w1)), g2 = w_reflectAt(look, dot(v, (w2 + w3) * 0.5)), g3 = w_reflectAt(look, dot(v, w3));
  float k = min(1.0, g1 * g1 + g2 * g2 + g3 * g3), dy = w_reflectAt(look, dot(v, wavef));
  // The glitter: on the wave normal itself, its lobe widened by the slope the pixel's mip level averaged away. The waves read with the open
  // sea's slope everywhere (GLINT_SLOPE: one bloom, the owner's choice), and the widened lobe given the light of the clamped sharp one (w_glitter).
  vec3 wg = (flatten(r1, GLINT_SLOPE) + flatten(r2, GLINT_SLOPE) * 0.4 + flatten(r3, GLINT_SLOPE) * 0.6) * 0.5;
  float alphaG = sqrt(t1.w * t1.w + w_glintVariance(p.xy, gx, gy, GLINT_SLOPE));
  vec3 glint = w_glitter(normalize(wg), -v, t1.xyz, t2.rgb, t1.w, alphaG) * t3.rgb * (lit * u_sun);
  if (u_mode > 2.5) { fragColor = vec4(min(max(glint.r, max(glint.g, glint.b)), 1.0), lit, 1.0 - t1.w / max(alphaG, 1.0e-9), 1.0); return; }
  vec3 extra = fogLinear * (inScatter * (1.0 - k)) + radiance * (k * dy) + glint;
  float through = transmittance * (1.0 - k)${ocean ? ' * caustic' : ''};
  float fogShare = 1.0 - k;
#endif
  if (u_mode > 1.5) {
    // Mode 2 ('terms'): red the path and green the depth, over the tile's depth range (64 m where it states none, and for the ocean), blue the lit share.
    float whole = ${ocean ? '64.0' : 'bedRange()'};
    fragColor = vec4(seen ? min(lw / whole, 1.0) : 1.0, depth / whole, lit, 1.0);
    return;
  }
${ocean ? '' : `#ifdef CAUSTICS
  through *= caustic;
#endif
`}
`}  fragColor = vec4(w_displayed(look, through, behind.r, extra.r), w_displayed(look, through, behind.g, extra.g), w_displayed(look, through, behind.b, extra.b), 1.0);
${flat ? '' : `  if (cover < 1.0) {
    // The uncovered share: the same surface with nothing behind it (bottomless: the deep colour's in-scatter, no light through).
    float inDeep = pow(min(kd / (kd + ks) * (1.0 - pow(0.98, (kd + ks) * MAX_PATH)), 1.0), 1.0 / 1.7);
    vec3 extraDeep = extra + fogLinear * ((inDeep - inScatter) * fogShare);
    float throughDeep = pow(0.98, MAX_PATH * kd) * fogShare;
    vec3 deep = vec3(w_displayed(look, throughDeep, 0.0, extraDeep.r), w_displayed(look, throughDeep, 0.0, extraDeep.g), w_displayed(look, throughDeep, 0.0, extraDeep.b));
    fragColor.rgb = mix(deep, fragColor.rgb, cover);
  }
${ocean ? `  mixed += weights[s] * fragColor.rgb;
  }
  fragColor.rgb = mixed;
` : ''}`}${ocean ? '' : `#ifdef CAUSTICS
  // B's alpha (read by nothing else) marks a region's water fragment: 253 with a bed hit, 254 without (anax3d.caustics counts them).
  fragColor.a = causticHit ? 253.0 / 255.0 : 254.0 / 255.0;
#endif
`}${ocean && !flat ? '  if (bare) fragColor.rgb = clamp(sceneSeen.rgb + (1.0 - sceneSeen.a) * (fragColor.rgb - u_background), 0.0, 1.0);\n' : ''}}`;
}
