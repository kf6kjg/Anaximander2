// ADR 0064's haze and sky pass, as GLSL ES 3.00 for the three.js page (ADR 0073). The text is the
// arithmetic of view3d-aerial.js line for line (`apply`, `along`, `pathPieces`, `walkColumns`, `beyond`, `lookAt`, `regionWindow`'s texel layout), so
// the golden vectors that pin the JS reference pin this too; eng/test-demo-browser.mjs --only-3d compares drawn pixels with the reference.
// Engine-free: this file is only a string and the constants it shares with the JS, so Node tests can read it. view3d-haze.js builds the material.
//
// Inputs: `colorTexture` and `depthTexture` are the opaque target's colour and depth. Grid positions are relative to the camera's region
// (u_camRegion, an absolute region index) so single precision holds; the eye-to-grid rotation is built in doubles every frame.
import {ATLAS_SIDE, MAX_COLUMNS, SKY_COLUMNS, SKY_ROWS, SPLIT_BUDGET, SPLIT_PIECES, WINDOW} from './view3d-aerial.js';

export const FRAGMENT_SHADER = `
precision highp float;
precision highp int;
precision highp sampler2D;
uniform sampler2D colorTexture;
uniform sampler2D depthTexture;
uniform sampler2D waterDepthTexture; // the water pass's own depth: the nearest water surface or pane of each pixel
uniform float u_waterDepth;          // 1 while the water pass draws
uniform sampler2D u_lookTex;
uniform sampler2D u_regionTex;
uniform sampler2D u_cellTex;
uniform sampler2D u_skyTex;
uniform vec2 u_nearFar;  // this frame's near and far planes (m)
uniform float u_reversed; // 1 with reversed floating-point depth
uniform vec2 u_tan;
uniform mat3 u_eyeToGrid;
uniform vec3 u_camLocal;
uniform vec2 u_camRegion;
uniform vec2 u_window;
uniform float u_void;
uniform vec3 u_background;  // the clear colour (the sky's horizon colour, as bytes)
uniform float u_waterTiles; // 1 while the page's water pass draws water without writing the opaque depth (on the Cesium page)
uniform vec2 u_zRange;  // the heights every fog box in the window lies within
uniform vec4 u_rect;    // the window columns (x0, y0, x1, y1) holding every fog box; empty when x0 > x1
uniform vec3 u_voidCol; // a column with no region: (-2 nothing, or -3 the ocean's void box and plane; water height; floor)
in vec2 v_textureCoordinates;
out vec4 fragColor;
const float NODEPTH = 1.0e30;
const int MAX_COLUMNS = ${MAX_COLUMNS};
const int SPLIT_PIECES = ${SPLIT_PIECES};
const int SPLIT_BUDGET = ${SPLIT_BUDGET};
uniform float u_mode;   // 0 the pass; diagnostics: 1 no haze (drawn colour or sky), 2 drawn/through a box/clear and distance, 3 haze terms

// The distance along the view axis of the depth buffer's value (viewDepth in view3d-logic.js): reversed floating-point depth (1 at the near plane,
// the clear value 0) or the standard buffer (0 at the near plane, the clear value 1), with this frame's near and far.
float depthToView(float r) {
  float n = u_nearFar.x, f = u_nearFar.y;
  if (u_reversed > 0.5) return r <= 0.0 ? NODEPTH : n * f / (r * (f - n) + n);
  if (r >= 0.9999999) return NODEPTH;
  float z = r * 2.0 - 1.0;
  return 2.0 * n * f / ((f + n) - z * (f - n));
}
// What was drawn nearest at a pixel: the opaque surface, or the water pass's surface or pane in front of it, so the haze ends there.
float viewDepth(vec2 uv) {
  float z = depthToView(texture(depthTexture, uv).r);
  return u_waterDepth > 0.5 ? min(z, depthToView(texture(waterDepthTexture, uv).r)) : z;
}
// The region texel of camera-region-local point p: (uniform or common look, water, atlas slot or -1 for one look or -2 for no region,
// lowest terrain); no region outside the window.
vec4 regionAt(vec3 p, out vec2 local) {
  vec2 off = floor(p.xy / 256.0);
  local = p.xy - off * 256.0;
  vec2 reg = u_camRegion + off - u_window;
  if (reg.x < 0.0 || reg.y < 0.0 || reg.x > ${WINDOW - 1}.0 || reg.y > ${WINDOW - 1}.0) return vec4(u_void, u_voidCol.y, u_voidCol.x, u_voidCol.z);
  return texelFetch(u_regionTex, ivec2(reg), 0);
}
int lookAt(vec3 p) {
  vec2 local;
  vec4 r = regionAt(p, local);
  if (r.z < 0.0) return int(r.x + 0.5);
  int slot = int(r.z + 0.5);
  ivec2 c = ivec2(clamp(floor(local / 4.0), 0.0, 63.0));
  vec4 v = texelFetch(u_cellTex, ivec2((slot % ${ATLAS_SIDE}) * 64 + c.x, (slot / ${ATLAS_SIDE}) * 64 + c.y), 0);
  return int(v.r * 255.0 + 0.5) + 256 * int(v.g * 255.0 + 0.5);
}
float toneOf(int look, int k) { return texelFetch(u_lookTex, ivec2(11 + k / 4, look), 0)[k - (k / 4) * 4]; }
float toneForward(int look, float e) {
  float x = clamp(e, 0.0, 1.0) * 16.0;
  int k = min(int(floor(x)), 15);
  float a = toneOf(look, k), b = toneOf(look, k + 1);
  return a + (b - a) * (x - float(k));
}
float toneInverse(int look, float d) {
  float a = toneOf(look, 0);
  if (d <= a) return 0.0;
  for (int k = 0; k < 16; k++) {
    float b = toneOf(look, k + 1);
    if (d <= b) { float span = b - a; return (float(k) + (span > 0.0 ? (d - a) / span : 0.0)) / 16.0; }
    a = b;
  }
  return 1.0;
}
float s2l(float c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
float l2s(float c) { return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }
vec3 scatterAt(int look, float q) {
  float knots[9] = float[9](0.0, 1.0 / 64.0, 1.0 / 16.0, 1.0 / 8.0, 0.25, 0.5, 1.0, 1.5, 2.0);
  q = clamp(q, 0.0, 2.0);
  int k = 0;
  for (int i = 0; i < 7; i++) if (q > knots[k + 1]) k++;
  float t = clamp((q - knots[k]) / (knots[k + 1] - knots[k]), 0.0, 1.0);
  return mix(texelFetch(u_lookTex, ivec2(2 + k, look), 0).rgb, texelFetch(u_lookTex, ivec2(3 + k, look), 0).rgb, t);
}
vec3 skyOf(vec3 dir) {
  vec3 light = texelFetch(u_lookTex, ivec2(1, int(u_void + 0.5)), 0).xyz;
  float row = clamp(dir.z, -1.0, 1.0) * 8.0 + 8.0;
  float column = acos(clamp(dot(dir, light), -1.0, 1.0)) / 3.14159265 * 7.0;
  return texture(u_skyTex, vec2((column + 0.5) / ${SKY_COLUMNS}.0, (row + 0.5) / ${SKY_ROWS}.0)).rgb;
}

// The early exit (beyond in JS): from column c (offset from the camera's region), entered at s0, the ray reaches no box of the window.
bool beyond(ivec2 c, vec3 dir, float s0) {
  vec2 w = floor(u_camRegion + 0.5) + vec2(c) - floor(u_window + 0.5);
  float z = u_camLocal.z + dir.z * s0;
  return u_rect.x > u_rect.z || (w.x < u_rect.x && dir.x <= 0.0) || (w.x > u_rect.z && dir.x >= 0.0) ||
    (w.y < u_rect.y && dir.y <= 0.0) || (w.y > u_rect.w && dir.y >= 0.0) ||
    (z > u_zRange.y && dir.z >= 0.0) || (z < u_zRange.x && dir.z <= 0.0);
}
// The region texel of column c (offset from the camera's region), as regionAt.
vec4 columnAt(ivec2 c) {
  ivec2 reg = ivec2(floor(u_camRegion + 0.5)) + c - ivec2(floor(u_window + 0.5));
  if (reg.x < 0 || reg.y < 0 || reg.x > ${WINDOW - 1} || reg.y > ${WINDOW - 1}) return vec4(u_void, u_voidCol.y, u_voidCol.x, u_voidCol.z);
  return texelFetch(u_regionTex, reg, 0);
}
// One piece of the sightline: len metres inside one fog box, eye outward (AerialHaze.Along; Beer-Lambert, no cap).
void piece(int look, float len, vec3 eyeDir, vec3 dir, inout vec3 T, inout vec3 A) {
  vec3 ext = texelFetch(u_lookTex, ivec2(0, look), 0).xyz;
  vec3 l = texelFetch(u_lookTex, ivec2(1, look), 0).xyz;
  float q = 1.0 - dot(eyeDir, vec3(l.y, max(l.z, -0.1), l.x)) * max(0.0, dot(dir, l));
  vec3 tr = exp(-ext * len);
  A += scatterAt(look, q) * T * (1.0 - tr);
  T *= tr;
}
// The stretch [a, b] of the ray clipped to heights [lo, hi] (clipToSlab); empty when b <= a.
vec2 slab(vec3 dir, float a, float b, float lo, float hi) {
  if (dir.z == 0.0) return u_camLocal.z >= lo && u_camLocal.z <= hi ? vec2(a, b) : vec2(0.0);
  float t1 = (lo - u_camLocal.z) / dir.z, t2 = (hi - u_camLocal.z) / dir.z;
  return vec2(max(a, min(t1, t2)), min(b, max(t1, t2)));
}
// The ray's piece inside one look's box over a region (r: its texel), if any.
void boxPiece(int look, vec4 r, float a, float b, vec3 eyeDir, vec3 dir, inout vec3 T, inout vec3 A, inout int pieces) {
  vec2 inside = slab(dir, a, b, r.w, r.y + texelFetch(u_lookTex, ivec2(0, look), 0).w);
  if (inside.y <= inside.x) return;
  piece(look, inside.y - inside.x, eyeDir, dir, T, A);
  pieces++;
}

void main() {
  vec4 base = texture(colorTexture, v_textureCoordinates);
  vec2 ndc = v_textureCoordinates * 2.0 - 1.0;
  vec3 ray = vec3(ndc.x * u_tan.x, ndc.y * u_tan.y, -1.0);   // eye space, per unit of view depth
  vec3 eyeDir = normalize(ray);
  vec3 dg = u_eyeToGrid * ray;                              // grid axes, per unit of view depth
  float rayLen = length(dg);
  vec3 dir = dg / rayLen;
  float zs = viewDepth(v_textureCoordinates);
  bool drawn = zs < NODEPTH * 0.5;
  // Something drawn without depth (a colour other than the clear colour): only the page's translucent water
  // leaves colour without depth.
  vec3 off = abs(base.rgb - u_background);
  bool waterOnly = u_waterTiles > 0.5 && !drawn && max(off.r, max(off.g, off.b)) > 1.5 / 255.0;
  // The surface: what was drawn, or the sky (nothing drawn: the ray runs on through every box it crosses).
  float dist = drawn ? zs * rayLen : NODEPTH;
  // The column walk (a 2D DDA over the 256 m region columns, relative to the camera's region; walkColumns and pathPieces in JS).
  vec2 delta = vec2(dir.x != 0.0 ? 256.0 / abs(dir.x) : NODEPTH, dir.y != 0.0 ? 256.0 / abs(dir.y) : NODEPTH);
  vec2 first = vec2(dir.x > 0.0 ? (256.0 - u_camLocal.x) / dir.x : dir.x < 0.0 ? -u_camLocal.x / dir.x : NODEPTH,
    dir.y > 0.0 ? (256.0 - u_camLocal.y) / dir.y : dir.y < 0.0 ? -u_camLocal.y / dir.y : NODEPTH);
  ivec2 stepTo = ivec2(dir.x > 0.0 ? 1 : -1, dir.y > 0.0 ? 1 : -1);
  // 1. The water plane: the first region column whose plane the ray crosses inside that column, before the drawn surface.
  // Also where only the water was drawn.
  if ((drawn || waterOnly) && dir.z < 0.0) {
    ivec2 c = ivec2(0);
    vec2 next = first;
    float s0 = 0.0;
    for (int i = 0; i < MAX_COLUMNS; i++) {
      if (beyond(c, dir, s0)) break;
      float s1 = min(min(next.x, next.y), dist);
      vec4 r = columnAt(c);
      if (r.z > -1.5 || r.z < -2.5) { float sw = (r.y - u_camLocal.z) / dir.z; if (sw >= s0 && sw < s1) { dist = sw; drawn = true; break; } }
      if (s1 >= dist) break;
      if (next.x < next.y) { c.x += stepTo.x; next.x += delta.x; } else { c.y += stepTo.y; next.y += delta.y; }
      s0 = s1;
    }
  }
  // 2. Beer-Lambert through every fog box the ray crosses before the surface, in order from the eye, no cap.
  vec3 T = vec3(1.0), A = vec3(0.0);
  int pieces = 0;
  {
    ivec2 c = ivec2(0);
    vec2 next = first;
    float s0 = 0.0;
    int budget = SPLIT_BUDGET;
    bool ended = false;
    for (int i = 0; i < MAX_COLUMNS; i++) {
      // Outside the boxes' columns and not heading back, above every box and not falling, or below every floor and not rising: done.
      if (beyond(c, dir, s0)) { ended = true; break; }
      float s1 = min(min(next.x, next.y), dist);
      vec4 r = columnAt(c);
      if (r.z > -1.5 || r.z < -2.5) {
        if (r.z < -0.5 || budget <= 0) boxPiece(int(r.x + 0.5), r, s0, s1, eyeDir, dir, T, A, pieces);
        else {
          vec2 span = slab(dir, s0, s1, r.w, r.y + 256.0);
          if (span.y > span.x) {
            float len = span.y - span.x;
            int n = max(1, min(min(int(ceil(len / 4.0)), SPLIT_PIECES), budget));
            budget -= n;
            for (int k = 0; k < SPLIT_PIECES; k++) {
              if (k >= n) break;
              float a = span.x + float(k) * len / float(n), b = span.x + float(k + 1) * len / float(n);
              boxPiece(lookAt(u_camLocal + dir * (0.5 * (a + b))), r, a, b, eyeDir, dir, T, A, pieces);
            }
          }
        }
      }
      s0 = s1;
      if (s1 >= dist) { ended = true; break; }
      if (next.x < next.y) { c.x += stepTo.x; next.x += delta.x; } else { c.y += stepTo.y; next.y += delta.y; }
    }
    // The walk is bounded: past it the ray runs on through the ocean's void, so the far ocean and the sky above it are hazed to the horizon.
    if (u_voidCol.x < -2.5 && !ended) boxPiece(int(u_void + 0.5), vec4(u_void, u_voidCol.y, -3.0, u_voidCol.z), s0, dist, eyeDir, dir, T, A, pieces);
  }
  if (u_mode > 1.5 && u_mode < 2.5) {   // red: 1 drawn, 0.5 sky through a box, 0 clear sky; green and blue: log2 of the drawn distance
    if (!drawn) { fragColor = vec4(pieces > 0 ? 0.5 : 0.0, 0.0, 0.0, 1.0); return; }
    float v = floor(clamp(log2(max(dist, 1.0)) / 32.0, 0.0, 1.0) * 65535.0);
    fragColor = vec4(1.0, floor(v / 256.0) / 255.0, mod(v, 256.0) / 255.0, 1.0);
    return;
  }
  vec3 shownBase = drawn ? base.rgb : skyOf(dir);
  if (u_mode > 0.5 && u_mode < 1.5) { fragColor = vec4(drawn ? base.rgb : shownBase, 1.0); return; }
  if (pieces == 0 && u_mode < 2.5) { fragColor = vec4(shownBase, 1.0); return; }
  // 3. The surface's look (the void look for the sky); 4. the display step undone.
  int s = drawn ? lookAt(u_camLocal + dir * dist) : int(u_void + 0.5);
  vec3 linear = vec3(s2l(toneInverse(s, shownBase.r)), s2l(toneInverse(s, shownBase.g)), s2l(toneInverse(s, shownBase.b)));
  A = min(A, vec3(10.0));
  float hdr = texelFetch(u_lookTex, ivec2(1, s), 0).w;
  vec3 b = hdr == 0.0 ? clamp(A * 2.0, 0.0, 1.0) : max(A * 2.0, 0.0);
  b = vec3(s2l(b.r), s2l(b.g), s2l(b.b)) * (hdr == 0.0 ? 1.0 : hdr);
  if (u_mode > 2.5) { fragColor = vec4(T.r, l2s(clamp(b.g, 0.0, 1.0)), l2s(clamp(b.b, 0.0, 1.0)), 1.0); return; }
  vec3 hazed = clamp(linear * T.r + b, 0.0, 1.0);
  // 5. Displayed again through the surface's tone table.
  fragColor = vec4(toneForward(s, l2s(hazed.r)), toneForward(s, l2s(hazed.g)), toneForward(s, l2s(hazed.b)), 1.0);
}`;
