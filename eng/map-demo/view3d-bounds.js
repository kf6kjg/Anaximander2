// Region bounds on the 3D page (ADR 0073 amended): each region's 256 m square is shown as the four vertical
// faces of its box, drawn as mostly transparent diagonal hatching, with no top. The Leaflet viewers draw the same boundary as a dashed outline.
//
// Shape. A face runs from the skirts' floor (the page's wall bottom, or the region's own `floor` in the look file if lower) to the top of the region's tile
// (the bounding box of its leaf in the index) and at least `MIN_ABOVE_WATER` above the region's water. A face two regions share is built once, spanning
// both regions' heights.
// Look. 45 degree stripes `PITCH` m apart and `LINE` m wide in the face's own metres (along the face plus height), antialiased by `fwidth`, and a flat
// faint alpha once a stripe is under `FLAT_BELOW_PX` pixels, so the faces neither shimmer nor vanish at a distance.
// Compositing. The faces are scene geometry but are drawn after the haze and the water pass, straight onto the canvas (engine `render(..., overlay)`):
// the shader reads the nearer of the opaque and the water depth and discards what lies behind it, so terrain, structures and water hide the faces and
// the faces are never fogged, refracted or tinted by the water; they write no depth. `THREE` is passed in, so Node can test the geometry.
import {DEPTH_TOLERANCE_GLSL} from './view3d-logic.js';

export const MAX_REGIONS = 64;       // the regions nearest the pivot that get faces
export const MIN_ABOVE_WATER = 30;   // metres a face stands above its region's water, at least
export const PITCH = 4, LINE = 0.5;  // stripe spacing and width, metres along the face's diagonal axes
export const COLOUR = [242, 243, 212].map(v => v / 255);    // #f2f3d4, Leaflet's boundary colour
export const SELECTED_COLOUR = [241, 189, 120].map(v => v / 255); // #f1bd78, Leaflet's destination rectangle
export const LINE_ALPHA = 0.2, FLAT_ALPHA = 0.06, SELECTED_BOOST = 1.8;
export const FLAT_BELOW_PX = 3;      // a stripe period under this many pixels is drawn as the flat alpha

/**
 * The faces of the regions in `regions` ([{x, y}]): one per distinct edge, `{edge, horizontal, x0, y0, x1, y1, bottom, top, selected}` with
 * (x0, y0) to (x1, y1) the edge in grid metres, `horizontal` true for an edge running east-west. `heights(region)` gives `{bottom, top}` of one region's
 * box; a shared edge takes the lowest bottom and the highest top. `selected` is the key ("x,y") of the region the destination names, or null: its four
 * faces are marked.
 */
export function boundsFaces(regions, heights, selected = null) {
  const faces = new Map();
  const add = (edge, horizontal, x0, y0, x1, y1, h, isSelected) => {
    const have = faces.get(edge);
    if (have) {
      have.bottom = Math.min(have.bottom, h.bottom);
      have.top = Math.max(have.top, h.top);
      have.selected ||= isSelected;
    } else faces.set(edge, {edge, horizontal, x0, y0, x1, y1, bottom: h.bottom, top: h.top, selected: isSelected});
  };
  for (const region of regions) {
    const {x, y} = region, h = heights(region), chosen = selected === `${x},${y}`;
    const [w, s, e, n] = [x * 256, y * 256, (x + 1) * 256, (y + 1) * 256];
    add(`h${x},${y}`, true, w, s, e, s, h, chosen);
    add(`h${x},${y + 1}`, true, w, n, e, n, h, chosen);
    add(`v${x},${y}`, false, w, s, w, n, h, chosen);
    add(`v${x + 1},${y}`, false, e, s, e, n, h, chosen);
  }
  return [...faces.values()].sort((a, b) => a.edge < b.edge ? -1 : 1);
}

/** One region's box heights from what the page knows: the look file's record (`floor`, `water`, or null), the index's top (or null), the page's wall bottom and the fallback water height. */
export function regionHeights({look = null, top = null, wallBottom = 0, ocean = null}) {
  const water = look?.water ?? ocean ?? 0;
  const base = Math.min(wallBottom, look?.floor ?? wallBottom);
  return {bottom: base, top: Math.max(top ?? -Infinity, water + MIN_ABOVE_WATER)};
}

/**
 * The faces as triangles: for each face six vertices (two triangles) of `[x - origin.x, y - origin.y, z]` with the attributes `along` (the vertex's
 * position along the face, 0 to 256, local to the region so the numbers stay small) and `emphasis` (1 for a selected region's faces). Returns typed arrays.
 */
export function boundsGeometry(faces, origin) {
  const position = new Float32Array(faces.length * 18), along = new Float32Array(faces.length * 6), emphasis = new Float32Array(faces.length * 6);
  faces.forEach((face, i) => {
    const corners = [[face.x0, face.y0, face.bottom, 0], [face.x1, face.y1, face.bottom, 256], [face.x1, face.y1, face.top, 256], [face.x0, face.y0, face.top, 0]];
    [0, 1, 2, 0, 2, 3].forEach((k, j) => {
      const [x, y, z, a] = corners[k];
      position.set([x - origin.x, y - origin.y, z], i * 18 + j * 3);
      along[i * 6 + j] = a;
      emphasis[i * 6 + j] = face.selected ? 1 : 0;
    });
  });
  return {position, along, emphasis};
}

/**
 * The stripes' coverage at a point of a face (the shader's arithmetic, in JS for the tests): `s` is along + height in metres, `periodsPerPixel` how many
 * stripe periods a pixel spans (1 / pitch in pixels). Returns the alpha before the selected boost.
 */
export function stripeAlpha(s, periodsPerPixel) {
  const smooth = (a, b, x) => { const t = Math.min(1, Math.max(0, (x - a) / (b - a))); return t * t * (3 - 2 * t); };
  const f = s / PITCH - Math.floor(s / PITCH), d = Math.min(f, 1 - f), half = LINE / PITCH / 2, px = Math.max(periodsPerPixel, 1e-6);
  const line = 1 - smooth(half - px / 2, half + px / 2, d);
  const near = 1 - smooth(1 / (2 * FLAT_BELOW_PX), 1 / FLAT_BELOW_PX, px);
  return FLAT_ALPHA + (LINE_ALPHA * line - FLAT_ALPHA) * near;
}

const VERTEX = `precision highp float;
uniform mat4 modelViewMatrix; uniform mat4 projectionMatrix;
in vec3 position; in float along; in float emphasis;
out float v_along; out float v_height; out float v_viewZ; out float v_emphasis;
void main() {
  vec4 view = modelViewMatrix * vec4(position, 1.0);
  v_along = along; v_height = position.z; v_viewZ = -view.z; v_emphasis = emphasis;
  gl_Position = projectionMatrix * view;
}`;

const FRAGMENT = `precision highp float; precision highp int;
uniform highp sampler2D u_depth; uniform vec2 u_nearFar; uniform float u_reversed;
uniform vec3 u_colour; uniform vec3 u_selected; uniform vec4 u_look; uniform vec2 u_stripe;
in float v_along; in float v_height; in float v_viewZ; in float v_emphasis;
out vec4 outColour;
${DEPTH_TOLERANCE_GLSL}
void main() {
  float r = texelFetch(u_depth, ivec2(gl_FragCoord.xy), 0).r, n = u_nearFar.x, f = u_nearFar.y;
  bool rev = u_reversed > 0.5;
  float z = rev ? n * f / (r * (f - n) + n) : 2.0 * n * f / ((f + n) - (r * 2.0 - 1.0) * (f - n));
  if (v_viewZ > z + depthTolerance(z, u_nearFar, u_reversed)) discard;
  float s = (v_along + v_height) / u_stripe.x;
  float px = max(fwidth(s), 1.0e-6);
  float d = min(fract(s), 1.0 - fract(s)), half_ = u_stripe.y / u_stripe.x * 0.5;
  float line = 1.0 - smoothstep(half_ - px * 0.5, half_ + px * 0.5, d);
  float near = 1.0 - smoothstep(0.5 / u_look.w, 1.0 / u_look.w, px);
  float a = u_look.y + (u_look.x * line - u_look.y) * near;
  a = min(1.0, a * mix(1.0, u_look.z, v_emphasis));
  outColour = vec4(mix(u_colour, u_selected, v_emphasis), a);
}`;

/**
 * The controller. `set({faces, origin})` replaces the faces; `scene` is what the engine draws after the haze; `bind(...)` is called by the engine with the
 * frame's depth texture and clip planes. `on` is whether the faces draw this frame.
 */
export function createBounds({THREE}) {
  const geometry = new THREE.BufferGeometry();
  const material = new THREE.RawShaderMaterial({
    glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: FRAGMENT, side: THREE.DoubleSide, transparent: true, depthTest: false, depthWrite: false,
    uniforms: {u_depth: {value: null}, u_nearFar: {value: new THREE.Vector2(0.3, 150000)}, u_reversed: {value: 0},
      u_colour: {value: new THREE.Vector3(...COLOUR)}, u_selected: {value: new THREE.Vector3(...SELECTED_COLOUR)},
      u_look: {value: new THREE.Vector4(LINE_ALPHA, FLAT_ALPHA, SELECTED_BOOST, FLAT_BELOW_PX)}, u_stripe: {value: new THREE.Vector2(PITCH, LINE)}},
  });
  material.name = 'anax-bounds';
  const mesh = new THREE.Mesh(geometry, material);
  mesh.frustumCulled = false;
  mesh.renderOrder = 1;
  const scene = new THREE.Scene();
  scene.add(mesh);
  let faces = [], requested = true, shown = true;
  return {
    scene,
    get faces() { return faces; },
    get requested() { return requested; },
    /** Whether the faces draw: asked for (the switch and the URL) and there is something to draw. */
    get on() { return requested && shown && faces.length > 0; },
    setRequested(on) { requested = Boolean(on); },
    set({faces: next, origin}) {
      faces = next;
      const {position, along, emphasis} = boundsGeometry(next, origin);
      geometry.setAttribute('position', new THREE.BufferAttribute(position, 3));
      geometry.setAttribute('along', new THREE.BufferAttribute(along, 1));
      geometry.setAttribute('emphasis', new THREE.BufferAttribute(emphasis, 1));
      geometry.setDrawRange(0, next.length * 6);
      geometry.computeBoundingSphere();
    },
    /** The faces' program, as an entry for view3d-programs.js. */
    programEntries: () => [{key: 'bounds', material, mesh}],
    /** The mesh's triangles as the GPU gets them, for the tests: how many, how many are not vertical, and the box they span. */
    inspect() {
      const p = geometry.getAttribute('position');
      let horizontal = 0, triangles = 0;
      const low = [Infinity, Infinity, Infinity], high = [-Infinity, -Infinity, -Infinity];
      if (p) {
        for (let i = 0; i + 2 < p.count; i += 3) {
          const a = [0, 1, 2].map(k => p.getComponent(i, k)), b = [0, 1, 2].map(k => p.getComponent(i + 1, k)), c = [0, 1, 2].map(k => p.getComponent(i + 2, k));
          const u = b.map((v, k) => v - a[k]), w = c.map((v, k) => v - a[k]);
          const normal = [u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2], u[0] * w[1] - u[1] * w[0]];
          if (Math.abs(normal[2]) > 1e-6 * Math.hypot(...normal)) horizontal++;
          triangles++;
          for (const v of [a, b, c]) v.forEach((value, k) => { low[k] = Math.min(low[k], value); high[k] = Math.max(high[k], value); });
        }
      }
      return {triangles, horizontal, low, high};
    },
    /** Called by the engine each frame it draws the faces. */
    bind({depth, planes, reversed}) {
      material.uniforms.u_depth.value = depth;
      material.uniforms.u_nearFar.value.set(planes[0], planes[1]);
      material.uniforms.u_reversed.value = reversed ? 1 : 0;
    },
    dispose() { geometry.dispose(); material.dispose(); },
  };
}
