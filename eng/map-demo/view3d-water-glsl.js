// The water pass's shaders (ADR 0076), GLSL ES 3.00 for the three.js page: `march`, `refractedRay`, `leaveWater`, `followWater`, `shadeOverScene`
// and `waterPath` of view3d-water.js, line for line, which the golden vectors of WaterView pin; eng/test-demo-browser.mjs --only-3d compares drawn pixels with them. The helpers
// (look, tone table, reflectance table, sky, glitter, waves) are the Cesium-era page's (ADR 0068, recovered from git at a8c89e9^) with its engine names
// replaced. Engine-free: only strings, so Node tests can read them. view3d-water-pass.js builds the materials.
//
// Inputs. `sceneColor` and `sceneDepth` are the opaque pass's colour and depth (target A); the pass draws over a copy of that colour (target B) and does its
// own depth test against A, so no water fragment shows where the opaque pass drew something in front of it. The view ray is bent at the surface or pane
// (Snell's law) and marched through A's depth to its first true hit, so what is behind, the path in the water and its fog belong to one ray. Grid positions are relative to the camera's
// region (`u_camRegion`, an absolute region index) as in the haze pass, so single precision holds; the eye-to-grid rotation is built in doubles every frame.
// The region window, look table and sky table are the haze pass's own textures. `u_propTex` is a surface's property texture (red the depth code, green the
// sun's lit share); a pane (`PANE` defined) has none.
import {ATLAS_SIDE, CELLS, SKY_COLUMNS, SKY_ROWS, WINDOW} from './view3d-aerial.js';
import {DEPTH_TOLERANCE_GLSL} from './view3d-logic.js';
import {COAST_METRES, OCCUPANCY_SIDE} from './view3d-ocean.js';
import {MIRROR_REACH, MIRROR_WAVE} from './view3d-reflect.js';
import {BED_MAX_PATH, BED_REFINE, BED_STEPS, DEPTH_RANGE, EDGE_FADE, EXIT_FADE, FAR_RIPPLE, GLINT_LEVELS, IOR, STRUCTURE_LIFT, STRUCTURE_REFINE, STRUCTURE_STEPS, OCEAN_DEPTH, LAYERS, MARCH_REACH, MARCH_STEPS, MARCH_THICKNESS, MARCH_THICKNESS_SHARE, MAX_PATH, MENISCUS, MENISCUS_PIXELS,
  MENISCUS_WIDTH, MIN_FORWARD, MIN_THICKNESS, PANE_GLINT, PANE_REFLECT_CAP, PANE_STEP, PLANE_TOLERANCE, PLANE_TOLERANCE_SHARE, REFINE_STEPS, REFRACT_SLOPE, WALK_COLUMNS,
  WARP} from './view3d-water.js';

const f = value => Number.isInteger(value) ? `${value}.0` : String(value);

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
  const pane = kind === true || kind === 'pane', ocean = kind === 'ocean' || kind === 'flat', flat = kind === 'flat';
  return `
precision highp float;
precision highp int;
precision highp sampler2D;
${pane ? '#define PANE 1' : ''}
${ocean ? '#define OCEAN 1' : ''}
${flat ? '#define FLAT 1' : ''}
${flat ? '' : `uniform sampler2D sceneColor;
uniform sampler2D sceneDepth;
uniform sampler2D refrColor; // the refraction source (view3d-planes.js): the opaque scene clipped at this water's plane, or A where it has none
uniform sampler2D refrDepth;
uniform float u_refrOn;      // the share of the bend this water's plane gets (0..1: eased in and out as it gains or loses a clipped source)`}
uniform sampler2D u_lookTex;
uniform sampler2D u_waterTex;
uniform sampler2D u_regionTex;
uniform sampler2D u_cellTex;
uniform sampler2D u_skyTex;
uniform sampler2D u_normal;
${ocean ? `uniform sampler2D u_occ;       // the regions around the view: red 1 in a cell that holds a region (R8, ${OCCUPANCY_SIDE} x ${OCCUPANCY_SIDE})
uniform vec2 u_occOrigin;      // the absolute region index of the texture's texel (0, 0)
uniform float u_oceanHeight;   // the ocean's height (grid metres)
uniform float u_oceanMode;     // 0 the ocean; 1 its coast diagnostic (red the ripple strength, green the distance to the coast / ${COAST_METRES} m, blue 1 where a region is near)` : `uniform sampler2D u_propTex;
uniform sampler2D u_bedTex;    // the tile's drape (its bed picture: the bed's colour under the water)
uniform vec3 u_tile;           // the tile's south-west corner (camera-region-local grid metres) and side; side 0: no bed to trace (the bent ray marches the scene)`}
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
                          // (red the glitter's brightest channel, linear, to 1; green the lit share; blue the lobe's widening, 1 - alpha / widened alpha)
uniform float u_glintVar[${GLINT_LEVELS}]; // the slope variance each mip level of the normal map averages away (lostVariance of view3d-water.js)
uniform float u_glintLevels;              // the table's length (0: no widening)
uniform vec3 u_background; // the colour the opaque target is cleared to (at alpha 0: its resolved alpha is the share of a pixel the opaque pass covered)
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
const float MARCH_REACH = ${f(MARCH_REACH)};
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
const int BED_STEPS = ${BED_STEPS};
const int BED_REFINE = ${BED_REFINE};
const float BED_MAX_PATH = ${f(BED_MAX_PATH)};
const float STRUCTURE_LIFT = ${f(STRUCTURE_LIFT)};
const float EXIT_FADE = ${f(EXIT_FADE)};
const int STRUCTURE_STEPS = ${STRUCTURE_STEPS};
const int STRUCTURE_REFINE = ${STRUCTURE_REFINE};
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
// The region texel of the column at offset cell from the camera's region (look, water height, atlas slot or -1, -2 none, -3 the ocean's void; floor).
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
float w_reflectAt(int look, float cosine) {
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
float w_displayed(int look, float through, float behind, float e) {
  float linear = through * w_s2l(w_toneInverse(look, clamp(behind, 0.0, 1.0))) + e;
  return w_toneForward(look, w_l2s(clamp(linear, 0.0, 1.0)));
}
vec3 w_wave(vec2 local, vec2 phase, vec2 s) {
  float wx = local.x + (cos(u_phase.x + ${WARP[0]} * local.x) + sin(u_phase.y + ${WARP[1]} * local.y)) * ${f(WARP[2])};
  return texture(u_normal, phase + vec2(wx * s.x, local.y * s.y)).xyz * 2.0 - 1.0;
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
  return textureGrad(u_normal, phase + vec2(wx * s.x, local.y * s.y), gx * s, gy * s).xyz * 2.0 - 1.0;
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
// scatterAt and piece of view3d-aerial-glsl.js: one stretch of the haze pass's sightline inside a look's fog box.
vec3 w_scatterAt(int look, float q) {
  float knots[9] = float[9](0.0, 1.0 / 64.0, 1.0 / 16.0, 1.0 / 8.0, 0.25, 0.5, 1.0, 1.5, 2.0);
  q = clamp(q, 0.0, 2.0);
  int k = 0;
  for (int i = 0; i < 7; i++) if (q > knots[k + 1]) k++;
  float t = clamp((q - knots[k]) / (knots[k + 1] - knots[k]), 0.0, 1.0);
  return mix(texelFetch(u_lookTex, ivec2(2 + k, look), 0).rgb, texelFetch(u_lookTex, ivec2(3 + k, look), 0).rgb, t);
}
// What the mirror shows at texel s (on: the texel is on the mirror) along the reflected ray r from the water point p, which is dist from the eye: its
// colour as linear light through look's display step, hazed over the reflected stretch as the haze pass hazes what it draws (one piece in the water's
// own fog box, from the water up to the box's top; the stretch from the eye to the water is the haze pass's own), and in alpha the share it covers (0:
// the sky shows). along is the reflected stretch's length.
vec4 mirrorRead(vec2 s, bool on, vec3 p, vec3 r, float dist, int look, out float along) {
  along = 0.0;
  if (!on) return vec4(0.0);
  vec4 c = textureLod(mirrorColor, s, 0.0);
  if (!(c.a > 0.0)) return vec4(0.0);
  float d = mirrorDistance(s);
  along = d < NODEPTH * 0.5 ? max(d - dist, 0.0) : MIRROR_REACH; // at a silhouette the nearest depth texel may be the clear value
  vec3 shown = clamp(c.rgb / c.a, 0.0, 1.0);
  vec3 lin = vec3(w_s2l(w_toneInverse(look, shown.r)), w_s2l(w_toneInverse(look, shown.g)), w_s2l(w_toneInverse(look, shown.b)));
  vec4 box = texelFetch(u_lookTex, ivec2(0, look), 0);
  float len = r.z > 0.0 ? min(along, max((u_mirrorHeight + box.w - p.z) / r.z, 0.0)) : along;
  vec4 light = texelFetch(u_lookTex, ivec2(1, look), 0);
  vec3 eyeDir = normalize(vec3((s * 2.0 - 1.0) * u_tan, -1.0));
  float q = 1.0 - dot(eyeDir, vec3(light.y, max(light.z, -0.1), light.x)) * max(0.0, dot(r, light.xyz));
  vec3 tr = exp(-box.xyz * len);
  vec3 A = min(w_scatterAt(look, q) * (1.0 - tr), vec3(10.0));
  float hdr = light.w;
  vec3 b = hdr == 0.0 ? clamp(A * 2.0, 0.0, 1.0) : max(A * 2.0, 0.0);
  b = vec3(w_s2l(b.r), w_s2l(b.g), w_s2l(b.b)) * (hdr == 0.0 ? 1.0 : hdr);
  return vec4(clamp(lin * tr.r + b, 0.0, 1.0), c.a);
}
// The surface's reflection (region water and the ocean): the mirror read along r, the reflected ray about the wave normal, from the water point p. The
// texel straight above p in the mirror (where flat water reflects it) gives the reflected ray's reach; the point that far along r is read (one
// reprojection step), so the waves move the reflection by what the reflected ray meets.
vec4 mirrorAt(vec3 p, vec3 r, float dist, int look, out float along) {
  bool on0;
  vec2 s0 = screenOf(mirrorEye(p), on0);
  float d0 = on0 ? mirrorDistance(s0) : NODEPTH;
  float reach = d0 < NODEPTH * 0.5 ? clamp(d0 - dist, 0.0, MIRROR_REACH) : MIRROR_REACH;
  bool on;
  vec2 s = screenOf(mirrorEye(p + r * reach), on);
  return mirrorRead(s, on, p, r, dist, look, along);
}
// A pane's reflection (where the mirror applies): a face is not the mirror's plane, so the mirror is read for the direction alone (what lies far
// along r as the mirror camera sees it), for a reflected ray that climbs; else nothing (the sky shows).
vec4 mirrorToward(vec3 p, vec3 r, float dist, int look, out float along) {
  along = 0.0;
  if (!(r.z > 0.0)) return vec4(0.0);
  bool on;
  vec2 s = screenOf(mirrorEye(vec3(u_camLocal.xy, 2.0 * u_mirrorHeight - u_camLocal.z) + r), on);
  return mirrorRead(s, on, p, r, dist, look, along);
}
#else
#define MIRROR_SHARE 0.0
#endif
`}
${ocean ? '' : `// The bed trace: traceBed of view3d-water.js. The tile's drape coordinate of a grid point (the square's nearest point outside it), and the
// bed's height there: the water's top less the property texture's depth.
vec2 bedUv(vec2 xy) { return clamp(vec2((xy.x - u_tile.x) / u_tile.z, 1.0 - (xy.y - u_tile.y) / u_tile.z), 0.0, 1.0); }
float bedHeight(vec2 xy, float top) { float c = textureLod(u_propTex, bedUv(xy), 0.0).r; return top - DEPTH_RANGE * c * c; }
float bedLimit(vec3 start, vec3 dir, float top) {
  return dir.z < 0.0 ? (start.z - (top - DEPTH_RANGE) + 0.01) / -dir.z : dir.z > 0.0 ? max((top - start.z) / dir.z, 0.0) : NODEPTH;
}
float leaveAt(float o, float d, float lo, float hi) { return d > 0.0 ? (hi - o) / d : d < 0.0 ? (lo - o) / d : NODEPTH; }
const int B_HIT = 0, B_EXIT = 1, B_NONE = 2;
int traceBed(vec3 start, vec3 dir, float top, float limit, bool bounded, out float s, out vec3 point) {
  float out_ = bounded ? max(0.0, min(leaveAt(start.x, dir.x, u_tile.x, u_tile.x + u_tile.z), leaveAt(start.y, dir.y, u_tile.y, u_tile.y + u_tile.z)))
    : NODEPTH;
  float reach = min(max(limit, 0.0), BED_MAX_PATH);
  float end = min(reach, out_);
  float lo = 0.0, gLo = start.z - bedHeight(start.xy, top);
  for (int k = 1; k <= BED_STEPS; k++) {
    float f = float(k) / float(BED_STEPS), sk = end * f * f;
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
  return out_ < reach ? B_EXIT : B_NONE;
}
// exitShare of view3d-water.js: the edge fade's share of the bend at a bed hit past the tile's edge.
float exitShare(vec3 q) {
  float beyond = max(max(max(u_tile.x - q.x, q.x - u_tile.x - u_tile.z), max(u_tile.y - q.y, q.y - u_tile.y - u_tile.z)), 0.0);
  return 1.0 - smoothstep(0.0, EXIT_FADE, beyond);
}
// structureFirst of view3d-water.js: a structure hit at q, cross metres along the ray, is taken over the bed trace when nearer and, inside the tile,
// standing more than STRUCTURE_LIFT above the bed.
bool structureFirst(float cross, vec3 q, int kind, float bedS, float top) {
  bool inside = q.x >= u_tile.x && q.x <= u_tile.x + u_tile.z && q.y >= u_tile.y && q.y <= u_tile.y + u_tile.z;
  if (inside && !(q.z > bedHeight(q.xy, top) + STRUCTURE_LIFT)) return false;
  return kind != B_HIT || cross < bedS;
}
`}

${ocean ? `// Whether the region at the absolute region index holds a region (the ocean is not drawn there; its own water is).
bool occupied(vec2 region) {
  vec2 t = region - u_occOrigin;
  if (t.x < 0.0 || t.y < 0.0 || t.x >= ${OCCUPANCY_SIDE}.0 || t.y >= ${OCCUPANCY_SIDE}.0) return false;
  return texelFetch(u_occ, ivec2(t), 0).r > 0.5;
}
// coastDistance of view3d-ocean.js: the distance in metres from p (camera-region-local) to the nearest region square among the nine cells around its cell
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
vec3 flatten(vec3 w, float keep) { return normalize(vec3(w.xy * keep, w.z)); }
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
  if (occupied(u_camRegion + floor(p.xy / 256.0))) discard;
${flat ? '' : `  // What the opaque pass drew in front of the ocean stays: the ocean is not shaded (and writes nothing) behind it. Where the opaque pass covered the
  // pixel only in part (a silhouette: A's alpha is the covered share), the multisample resolve blended the clear colour into the uncovered share and
  // the resolved depth may be either side's; there the ocean, with nothing behind it, takes the uncovered share's place (bare), drawn at A's depth so
  // the depth test keeps it (the coast's bright dotted line was the clear colour, the sky's horizon, left in those pixels).
  float sceneRaw = texture(sceneDepth, uv).r;
  float sceneZ = depthOf(sceneRaw);
  vec4 sceneSeen = texture(sceneColor, uv);
  bool drawn = sceneZ < NODEPTH * 0.5;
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
  int look = ${ocean ? 'voidLook' : 'w_lookAt(q)'};
  vec4 t0 = w_water(look, 0), t1 = w_water(look, 1), t2 = w_water(look, 2), t3 = w_water(look, 3);
#ifdef PANE
  float top = max(waterOf(columnAt(floor(q.xy / 256.0))), p.z);
  vec3 normal = face;
#else
${ocean ? `  // The ripple strength falls from 1 at a region's edge to 0 at ${COAST_METRES} m (OceanRing.Weight), and the waves flatten with it to FAR_RIPPLE (the open sea
  // keeps a faint ripple).
  float coast = coastDistance(p.xy);
  float ripple = coast >= NODEPTH * 0.5 ? 0.0 : 1.0 - smoothstep(0.0, ${COAST_METRES}.0, coast);
  if (u_oceanMode > 0.5) { fragColor = vec4(ripple, min(coast / ${COAST_METRES}.0, 1.0), coast < NODEPTH * 0.5 ? 1.0 : 0.0, 1.0); return; }
  float keep = ${f(FAR_RIPPLE)} + ${f(1 - FAR_RIPPLE)} * ripple;
  float depth = ${f(OCEAN_DEPTH)}, lit = 1.0;
  vec3 w1 = flatten(w_wave(p.xy, u_layer0, vec2(${LAYERS[0][0]}, ${LAYERS[0][1]})), keep);
  vec3 w2 = flatten(w_wave(p.xy, u_layer1, vec2(${LAYERS[1][0]}, ${LAYERS[1][1]})), keep);
  vec3 w3 = flatten(w_wave(p.xy, u_layer2, vec2(${LAYERS[2][0]}, ${LAYERS[2][1]})), keep);
  float top = u_oceanHeight;
` : `  vec4 prop = texture(u_propTex, vUv);
  float depth = ${f(DEPTH_RANGE)} * prop.r * prop.r, lit = clamp(prop.g, 0.0, 1.0);
  vec3 w1 = w_wave(p.xy, u_layer0, vec2(${LAYERS[0][0]}, ${LAYERS[0][1]}));
  vec3 w2 = w_wave(p.xy, u_layer1, vec2(${LAYERS[1][0]}, ${LAYERS[1][1]}));
  vec3 w3 = w_wave(p.xy, u_layer2, vec2(${LAYERS[2][0]}, ${LAYERS[2][1]}));
  float top = p.z;
`}  vec3 wavef = (w1 + w2 * 0.4 + w3 * 0.6) * 0.5;
  vec3 n = normalize(vec3(wavef.x * t2.a, wavef.y * t3.a, wavef.z));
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
  bool drawnW = zW < NODEPTH * 0.5${ocean ? ' && !front' : ''};
  float sceneW0 = drawnW ? max(dist * (zW / max(fragZ, 1.0e-6) - 1.0), 0.0) : NODEPTH;
  // REFRACT is defined only while refraction is on (compiled out, the unused march still cost SwiftShader about 15 % of a frame).
#ifdef REFRACT
  // A region's water with its bed bends whether or not its plane has a clipped source (the bed needs none); the march alone needs one.
  bool on = u_refract > 0.0 && (u_refrOn > 0.0${ocean ? '' : ' || u_tile.z > 0.0'});
#else
  const bool on = false;
#endif
  bool airSample = false;
  vec3 dir = v;
  float scene = sceneW0;
  vec2 at = uv;
  // Where the bed shows: its colour is the tile's drape at bedXY, not a pixel of the scene.
  bool fromBed = false;
  vec2 bedXY = p.xy;
  float bedShare = 1.0;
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
${ocean ? '' : `    // bedRay of view3d-water.js: the bent ray traced against the tile's bed; the clipped source marched only for a structure standing on the bed, the
    // nearer taken. A march lost behind an occluder the camera cannot see past leaves the bed's hit standing. Where the trace leaves the tile first,
    // the march alone (below).
    if (u_tile.z > 0.0) {
      float bS;
      vec3 bQ;
      int bKind = traceBed(p, t, top, bedLimit(p, t, top), true, bS, bQ);
      if (bKind != B_EXIT) {
        traced = true;
        dir = t;
        bool structure = false;
        if (rate >= MIN_FORWARD) {
          float span = MARCH_REACH * (drawnW ? sceneW0 * dot(v, bentAt) / dot(t, bentAt) : dist);
          if (t.z > 0.0) span = min(span, max((top - p.z) / t.z, 0.0));
          vec2 hitAt, crossAt;
          float hitZ, cross;
          int mk = marchWith(refrDepth, vEye, fragZ, tEye, rate, span, STRUCTURE_STEPS, STRUCTURE_REFINE, hitAt, hitZ, cross, crossAt);
          if (mk == M_HIT) {
            vec3 q = gridAt(hitAt, hitZ);
            if (!(t.z < 0.0 && q.z > top + planeTolerance(hitZ)) && structureFirst(cross, q, bKind, bS, top)) { structure = true; scene = cross; at = crossAt; }
          }
        }
        if (!structure) {
          scene = bKind == B_HIT ? bS : NODEPTH;
          fromBed = bKind == B_HIT;
          bedXY = bQ.xy;
        }
      } else {
        // The edge fade (bedRay's 'edge'): the bed read on past the tile's edge, the bend's share falling to the unbent ray EXIT_FADE metres beyond it.
        traced = true;
        float fS;
        vec3 fQ;
        int fKind = traceBed(p, t, top, bedLimit(p, t, top), false, fS, fQ);
        float share = fKind == B_HIT ? exitShare(fQ) : 0.0;
        if (share > 0.0) {
          dir = normalize(mix(v, t, share));
          scene = drawnW ? mix(sceneW0, fS, share) : fS;
          fromBed = true;
          bedShare = share;
          bedXY = clamp(fQ.xy, u_tile.xy, u_tile.xy + u_tile.z);
        }
      }
    }
`}    if (!traced && rate >= MIN_FORWARD && u_refrOn > 0.0) {
      float span = MARCH_REACH * (drawnW ? sceneW0 * dot(v, bentAt) / dot(t, bentAt) : dist);
      if (t.z > 0.0) span = min(span, max((top - p.z) / t.z, 0.0));
      vec2 hitAt, crossAt;
      float hitZ, cross;
      int m = marchRay(refrDepth, vEye, fragZ, tEye, rate, span, hitAt, hitZ, cross, crossAt);
      if (m == M_HIT) {
        if (!(t.z < 0.0 && heightAt(hitAt, hitZ) > top + planeTolerance(hitZ))) {
          // The bend's share (the reference's share times its fade): eased with the plane's source, and faded out toward the screen's edge, where the
          // march would soon leave the screen, so the view slides to the unbent ray instead of switching to it.
          float w = u_refrOn * edgeFade(crossAt);
          dir = normalize(mix(v, t, w));
          scene = drawnW ? mix(sceneW0, cross, w) : cross;
          vec3 shownEye = normalize(mix(normalize(vEye), normalize(vEye + tEye * cross), w));
          bool onShown;
          at = screenOf(shownEye, onShown);
        }
      } else if (m == M_NOTHING || (m == M_LOST && t.z > 0.0)) { dir = normalize(mix(v, t, u_refrOn)); scene = NODEPTH; at = mix(uv, hitAt, u_refrOn); }
    }
  }
  bool seen, sky;
  int exitKind;
  float l = pathInWater(p, dir, top, scene, seen, sky, exitKind);
  float path = l, shownAt = 0.0;
  vec3 shownDir = dir;
  int shows;
  if (exitKind != X_TOP) shows = beyondOf(p, dist, dir, exitKind, l, scene, shownAt);
  else if (!on) { shows = scene < NODEPTH * 0.5 ? SHOW_SAMPLE : SHOW_SKY; airSample = true; }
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
    } else {
      // Totally reflected: on inside the water from the top plane, to what the march meets under the plane, a side exit, or the deep colour.
      bool hit = m == M_HIT && !(qz > e.z + planeTolerance(hitZ));
      float along = hit ? cross : NODEPTH;
      fromBed = false;
${ocean ? '' : `      // With the bed the reflected ray is traced against it too: the bed's hit unless a structure stands nearer.
      if (u_tile.z > 0.0) {
        float b2S;
        vec3 b2Q;
        int b2 = traceBed(e, b, top, bedLimit(e, b, top), true, b2S, b2Q);
        if (b2 != B_EXIT && !(hit && structureFirst(cross, gridAt(hitAt, hitZ), b2, b2S, top))) {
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
    }
  }
  seen = shows != SHOW_NONE;
  float lw = seen ? clamp(path, MIN_THICKNESS, MAX_PATH) : MAX_PATH;
  vec3 fogLinear = vec3(w_s2l(t0.r), w_s2l(t0.g), w_s2l(t0.b));
  float kd = t0.a, ks = 1.0 / max(t1.x, 0.3);
  float inScatter = pow(min(kd / (kd + ks) * (1.0 - pow(0.98, (kd + ks) * lw)), 1.0), 1.0 / 1.7);
  float transmittance = pow(0.98, lw * kd);
  vec3 behind = shows == SHOW_SKY ? w_skyOf(shownDir) : shows == SHOW_SEA ? oceanSeen(voidLook, shownDir, shownAt)
    : airSample ? texture(sceneColor, at).rgb : texture(refrColor, at).rgb;
${ocean ? '' : `  // The bed seen: the tile's drape at the hit, read with the fragment's own footprint grown along the path.
  if (shows == SHOW_SAMPLE && fromBed) {
    float grow = (dist + path) / max(dist, 1.0e-3) / u_tile.z;
#ifdef PANE
    float foot = max(length(gx), length(gy)) * grow;
    vec3 bedSeen = textureGrad(u_bedTex, bedUv(bedXY), vec2(foot, 0.0), vec2(0.0, foot)).rgb;
#else
    vec3 bedSeen = textureGrad(u_bedTex, bedUv(bedXY), vec2(gx.x, -gx.y) * grow, vec2(gy.x, -gy.y) * grow).rgb;
#endif
    behind = mix(behind, bedSeen, bedShare);
  }
`}
#ifdef PANE
  // An open face of the water held by an invisible wall: a flat interface with the Fresnel reflection of the sky, a faint sun specular and the
  // meniscus line along the top edge; no waves (owner).
  float depth = 0.0, lit = 0.0;
  float fr = min(w_fresnel(-dot(v, face)), PANE_REFLECT_CAP);
  vec3 glint = w_punctual(face, -v, t1.xyz, t2.rgb, t1.w) * t3.rgb * PANE_GLINT;
  vec3 faceSky = w_radiance(voidLook, reflect(v, face));
  float footprint = 2.0 * fragZ * u_tan.y / u_res.y;
  float m = MENISCUS * (1.0 - smoothstep(0.0, max(MENISCUS_WIDTH, MENISCUS_PIXELS * footprint), top - p.z));
  vec3 lipNormal = normalize(face + vec3(0.0, 0.0, 1.0));
  vec3 lipSky = m > 0.0 ? w_radiance(voidLook, reflect(v, lipNormal)) : vec3(0.0);
  vec4 mirrorSeen = vec4(0.0);
  float mirrorAlong = 0.0;
#ifdef MIRROR
  // Where the reflected ray climbs into what the mirror of the pane's water holds, that replaces the sky.
  if (u_mirrorOn > 0.0) {
    mirrorSeen = mirrorToward(p, reflect(v, face), dist, look, mirrorAlong);
    faceSky = mix(faceSky, mirrorSeen.rgb, mirrorSeen.a * u_mirrorOn);
    if (m > 0.0) {
      float lipAlong;
      vec4 lip = mirrorToward(p, reflect(v, lipNormal), dist, look, lipAlong);
      lipSky = mix(lipSky, lip.rgb, lip.a * u_mirrorOn);
    }
  }
#endif
  // Mode 4 ('mirror'): red the mirror's share in the reflection, green the reflected stretch / 256 m, blue the plane's share of the mirror.
  if (u_mode > 3.5) { fragColor = vec4(mirrorSeen.a * MIRROR_SHARE, min(mirrorAlong / 256.0, 1.0), MIRROR_SHARE, 1.0); return; }
  if (u_mode > 2.5) { fragColor = vec4(min(max(glint.r, max(glint.g, glint.b)), 1.0), 0.0, 0.0, 1.0); return; }
  vec3 extra = fogLinear * (inScatter * (1.0 - fr)) + faceSky * fr + glint;
  float through = transmittance * (1.0 - fr);
  if (m > 0.0) {
    extra = extra * (1.0 - m) + lipSky * m;
    through *= 1.0 - m;
  }
#else
  float g1 = w_reflectAt(look, dot(v, w1)), g2 = w_reflectAt(look, dot(v, (w2 + w3) * 0.5)), g3 = w_reflectAt(look, dot(v, w3));
  float k = min(1.0, g1 * g1 + g2 * g2 + g3 * g3), dy = w_reflectAt(look, dot(v, wavef));
  vec3 radiance = w_radiance(voidLook, reflect(v, n));
  vec4 mirrorSeen = vec4(0.0);
  float mirrorAlong = 0.0;
#ifdef MIRROR
  // What stands above the water (terrain, structures) is reflected from the mirror of this water's plane in place of the sky, along the
  // reflected ray about the wave normal (its tilt scaled by MIRROR_WAVE), weighted by the same Fresnel terms as the sky.
  if (u_mirrorOn > 0.0) {
    vec3 r = reflect(v, normalize(vec3(n.xy * MIRROR_WAVE, n.z)));
    if (!(r.z > 0.0)) r = vec3(v.xy, -v.z);
    mirrorSeen = mirrorAt(p, r, dist, look, mirrorAlong);
    radiance = mix(radiance, mirrorSeen.rgb, mirrorSeen.a * u_mirrorOn);
  }
#endif
  // Mode 4 ('mirror'): red the mirror's share in the reflection, green the reflected stretch / 256 m, blue the plane's share of the mirror.
  if (u_mode > 3.5) { fragColor = vec4(mirrorSeen.a * MIRROR_SHARE, min(mirrorAlong / 256.0, 1.0), MIRROR_SHARE, 1.0); return; }
  // The glitter: on the wave normal itself, its lobe widened by the slope the pixel's mip level averaged away.
  float alphaG = sqrt(t1.w * t1.w + w_glintVariance(p.xy, gx, gy, ${ocean ? 'keep' : '1.0'}));
  vec3 glint = w_punctual(normalize(wavef), -v, t1.xyz, t2.rgb, alphaG) * t3.rgb * lit;
  if (u_mode > 2.5) { fragColor = vec4(min(max(glint.r, max(glint.g, glint.b)), 1.0), lit, 1.0 - t1.w / max(alphaG, 1.0e-9), 1.0); return; }
  vec3 extra = fogLinear * (inScatter * (1.0 - k)) + radiance * (k * dy) + glint;
  float through = transmittance * (1.0 - k);
#endif
  if (u_mode > 1.5) { fragColor = vec4(seen ? min(lw / 64.0, 1.0) : 1.0, depth / 64.0, lit, 1.0); return; }
`}  fragColor = vec4(w_displayed(look, through, behind.r, extra.r), w_displayed(look, through, behind.g, extra.g), w_displayed(look, through, behind.b, extra.b), 1.0);
${ocean && !flat ? '  if (bare) fragColor.rgb = clamp(sceneSeen.rgb + (1.0 - sceneSeen.a) * (fragColor.rgb - u_background), 0.0, 1.0);\n' : ''}}`;
}
