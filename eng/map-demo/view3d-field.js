// The structure fields (ADR 0076 amended). For each water plane in view (nearest first, at most FIELD_PLANES a frame) the page draws the
// submerged structures (the tiles' structure meshes, on their own camera layer) straight down from the plane and straight up from the field's depth under it,
// orthographically, over the plane's water in view: a square of FIELD_SIZE texels a side holding, per texel, the colour seen from above and the top and
// bottom heights of what stands there under the plane (relative to it). Where the first surface seen from above is a back face and a solid is also open
// at the plane from the other side (`cutByPlane`), the column is cut by the plane (a post standing out of the water), and its top is the plane; any other
// back face is an open or inside-out piece, held at its own height. The water's shader traces its bent ray through the field (`traceField` of
// view3d-water.js) with the bed, the nearer hit winning, instead of marching the screen's depth for structures, which lost them behind
// occluders and off the screen and broke them into shards as the camera moved.
//
// The square's texel is a power of two of metres, its corner a whole number of texels: a texel always covers the same piece of the grid, so the field
// does not shimmer as the camera moves. The logic (`footprint`, `fieldFrame`, `structureBox`) is engine-free for Node tests; `createFieldPasses` draws.
import {planeKey} from './view3d-planes.js';
import {DEPTH_RANGE, FIELD_COARSE, MAX_DEPTH_RANGE} from './view3d-water.js';
import {AMBIENT_ATTRIBUTE, GRID_ATTRIBUTE, MODE_GRID, MODE_INSTANCE, MODE_NONE, PLANT_LIGHT_GLSL, SAMPLE_ATTRIBUTE, WATER_ATTRIBUTE, plantLightUniforms} from './view3d-plants.js';
import {STRUCTURE_CAUSTIC_GLSL} from './view3d-structure-caustics.js';

/** Texels along a side of a field. */
export const FIELD_SIZE = 1024;
/** The finest texel (metres). */
export const FIELD_MIN_TEXEL = 1 / 32;
/** How far from the eye (horizontally, metres) a field reaches. */
export const FIELD_REACH = 256;
/** The most planes given a field in a frame (nearest first). */
export const FIELD_PLANES = 3;
/** How far under its plane a field sees (metres) where no tile of the plane states a depth range: the deepest bed such a tile's code holds (64 m) and a margin. */
export const FIELD_DEPTH = 80;
/** The margin under the deepest bed, and the deepest a field sees (its half floats hold metres, and EMPTY_TOP marks an empty texel far under that). */
export const FIELD_MARGIN = FIELD_DEPTH - DEPTH_RANGE, FIELD_MAX_DEPTH = MAX_DEPTH_RANGE + FIELD_MARGIN;
/** How far under its plane a field sees, from the deepest depth range of the plane's tiles in view (`range`, metres; ADR 0076 amended 2026-12-21). */
export const fieldDepth = range => Math.min(Math.max(FIELD_DEPTH, (range > 0 ? range : 0) + FIELD_MARGIN), FIELD_MAX_DEPTH);
/** The camera layer the tiles' structure meshes are on as well as the opaque pass's (view3d-tiles.js). */
export const STRUCTURE_LAYER = 2;
/** Whether a mesh is one of the Linden plants (ADR 0080): an instanced mesh (only the plant contents use instancing), or under a node the server marks
 * `extras.anaximander.plant` (the loader keeps a node's extras as its `userData`). */
export function isPlant(mesh) {
  if (mesh.isInstancedMesh) return true;
  for (let o = mesh; o; o = o.parent) if (o.userData?.anaximander?.plant) return true;
  return false;
}

/**
 * Whether the plane cuts a solid at a texel whose first face seen down from the plane is a back face (ADR 0076 amended 2026-12-22). Such a face is the
 * inside of a solid's bottom (a post standing out of the water) or an open or inside-out piece of the build, however far down; what stands over the plane
 * at that same texel tells them apart. A solid that goes on through the plane is also left through a back face looking up: the nearest face over the
 * plane is one (`back` and `front`: the nearest back and front face's `nearness`, 0 for none), or, where another solid's underside comes first inside it
 * (a post running up into its deck), more back faces than front ones lie over the plane (`count`, back less front). Nothing above, or a closed build
 * hanging clear over the water, cuts nothing.
 */
export const cutByPlane = (back, front, count) => back > front || count > 0.5;
/** How near a face `z` metres over the plane is (more is nearer; in (0, 1], so that 0 says no face), in the half floats of the pass over the plane. */
export const nearness = z => 1 / (1 + Math.max(z, 0));
/** The pass over the plane looks up from this far under it (metres), so that a solid whose top lies flush with the water is cut by it, not lost. */
export const FIELD_FLUSH = 0.01;

/**
 * Whether a structure crosses a plane at `height` within a field's squares: `boxes` and `frames` as for `structureBox`. Where none does, no solid is
 * cut by the plane and the pass over it is not drawn.
 */
export function crossesPlane(boxes, frames, height) {
  const squares = [].concat(frames).map(f => ({x0: f.x0, y0: f.y0, x1: f.x0 + f.n * f.texel, y1: f.y0 + f.n * f.texel}));
  return boxes.some(b => b.z0 < height && b.z1 > height - FIELD_FLUSH && squares.some(square => overlap(b, square)));
}

/**
 * The heights an empty texel holds (relative to the plane): its top under anything; its bottom the field's floor (a texel with a top but
 * nothing seen from below it is a column down to the bed, which the trace stops at). The coarse cells' empty range is [EMPTY_BOTTOM, EMPTY_TOP].
 */
export const EMPTY_TOP = -1e4, EMPTY_BOTTOM = 1e4;

/**
 * The part of a horizontal plane at `height` a camera sees, as a box {x0, y0, x1, y1} (grid metres): where the rays through the frustum's four corners
 * (unit directions, grid axes) meet the plane, or FIELD_REACH along a corner ray that does not meet it, with the eye's own place, clipped to the eye
 * plus or minus FIELD_REACH.
 */
export function footprint(eye, corners, height, reach = FIELD_REACH) {
  const xs = [eye[0]], ys = [eye[1]];
  for (const d of corners) {
    const t = d[2] !== 0 ? (height - eye[2]) / d[2] : -1, level = Math.hypot(d[0], d[1]);
    if (t > 0 && t * level <= reach) { xs.push(eye[0] + d[0] * t); ys.push(eye[1] + d[1] * t); }
    else if (level > 1e-9) { xs.push(eye[0] + d[0] / level * reach); ys.push(eye[1] + d[1] / level * reach); }
  }
  return {x0: Math.max(Math.min(...xs), eye[0] - reach), y0: Math.max(Math.min(...ys), eye[1] - reach),
    x1: Math.min(Math.max(...xs), eye[0] + reach), y1: Math.min(Math.max(...ys), eye[1] + reach)};
}

/** The overlap of two boxes {x0, y0, x1, y1}, or null. */
export function overlap(a, b) {
  const r = {x0: Math.max(a.x0, b.x0), y0: Math.max(a.y0, b.y0), x1: Math.min(a.x1, b.x1), y1: Math.min(a.y1, b.y1)};
  return r.x1 > r.x0 && r.y1 > r.y0 ? r : null;
}

/**
 * The square of a field covering `area` {x0, y0, x1, y1} (grid metres): {x0, y0, texel, n}, n = `size` texels a side, the texel the least power of
 * two of metres (at least FIELD_MIN_TEXEL) whose square, its corner rounded down to whole texels, holds the area. `previous` (last frame's texel) is
 * kept while it is at most twice the texel needed, so a field does not switch back and forth at a threshold.
 */
export function fieldFrame(area, previous = null, size = FIELD_SIZE) {
  const extent = Math.max(area.x1 - area.x0, area.y1 - area.y0, 0);
  let texel = Math.max(FIELD_MIN_TEXEL, 2 ** Math.ceil(Math.log2(Math.max(extent, 1e-6) / (size - 1))));
  if (previous && previous >= texel && previous <= 2 * texel) texel = previous;
  return {x0: Math.floor(area.x0 / texel) * texel, y0: Math.floor(area.y0 / texel) * texel, texel, n: size};
}

/**
 * The fine square near the eye: the far square's texel is set by how much water is in view, which from a low camera is hundreds of metres
 * and half a metre a texel, too coarse for a post a few metres away. The near square's texel is the least power of two (at least FIELD_MIN_TEXEL) of
 * NEAR_PIXELS pixels' footprint at the eye's height over the plane (`pixel`: metres a pixel spans per metre of distance), centred NEAR_LEAD of its side
 * ahead of the eye along `forward` (the view's level direction); null where it would be no finer than the far square. `previous` as for `fieldFrame`.
 */
export const NEAR_PIXELS = 2, NEAR_LEAD = 0.3;
export function nearFrame(eye, forward, height, pixel, far, previous = null, size = FIELD_SIZE) {
  const reach = Math.max(Math.abs(eye[2] - height), 1) * pixel * NEAR_PIXELS;
  let texel = Math.max(FIELD_MIN_TEXEL, 2 ** Math.ceil(Math.log2(reach)));
  if (previous && previous >= texel && previous <= 2 * texel) texel = previous;
  if (!(texel < far.texel)) return null;
  const side = size * texel, level = Math.hypot(forward[0], forward[1]);
  const lead = level > 1e-6 ? side * NEAR_LEAD / level : 0;
  const cx = eye[0] + forward[0] * lead, cy = eye[1] + forward[1] * lead;
  return {x0: Math.floor((cx - side / 2) / texel) * texel, y0: Math.floor((cy - side / 2) / texel) * texel, texel, n: size};
}

/**
 * The bounds {x0, y0, z0, x1, y1, z1} (grid metres) of the structures under a plane at `height` within a field's squares (`frames`, one or two):
 * `boxes` are the structure meshes' boxes {x0, y0, z0, x1, y1, z1}; those that reach under the plane and into a square count, clipped to the squares
 * and to [height - depth, height] (`depth` the field's, `fieldDepth`). Null where none does: the plane needs no field.
 */
export function structureBox(boxes, frames, height, depth = FIELD_DEPTH) {
  const squares = [].concat(frames).map(f => ({x0: f.x0, y0: f.y0, x1: f.x0 + f.n * f.texel, y1: f.y0 + f.n * f.texel}));
  let out = null;
  for (const b of boxes) {
    if (!(b.z0 < height) || !(b.z1 > height - depth)) continue;
    for (const square of squares) {
      const o = overlap(b, square);
      if (!o) continue;
      const z0 = Math.max(b.z0, height - depth), z1 = Math.min(b.z1, height);
      out = out ? {x0: Math.min(out.x0, o.x0), y0: Math.min(out.y0, o.y0), z0: Math.min(out.z0, z0), x1: Math.max(out.x1, o.x1), y1: Math.max(out.y1, o.y1),
        z1: Math.max(out.z1, z1)} : {...o, z0, z1};
    }
  }
  return out;
}

// An instanced mesh (the Linden plants, ADR 0080) places each copy by its instance matrix first; the one program serves both (u_instanced says which).
// A plant's baked light (ADR 0082, view3d-plants.js) needs its model-frame position, sky-only light and slot or sample; other meshes lack those
// attributes and read the constant default, which the fragment never uses (u_plantLight is 0 for them).
const VERTEX = `
precision highp float;
uniform mat4 modelMatrix;
uniform mat4 modelViewMatrix;
uniform mat4 projectionMatrix;
uniform float u_instanced;
uniform float u_plantWater;
in vec3 position;
in vec2 uv;
in vec4 color;
in mat4 instanceMatrix;
in vec4 ${AMBIENT_ATTRIBUTE};
in float ${GRID_ATTRIBUTE};
in vec4 ${SAMPLE_ATTRIBUTE};
in vec4 ${WATER_ATTRIBUTE};
out float vZ;
out vec3 vWorld;
out vec2 vUv;
out vec4 vColor;
out vec3 vAnaxAmbient;
out vec3 vAnaxLocal;
out float vAnaxSlot;
out vec4 vAnaxLight;
out vec3 vAnaxWater;
void main() {
  vec4 local = u_instanced > 0.5 ? instanceMatrix * vec4(position, 1.0) : vec4(position, 1.0);
  vWorld = (modelMatrix * local).xyz;
  vZ = vWorld.z;
  vUv = uv;
  vColor = color;
  vAnaxAmbient = ${AMBIENT_ATTRIBUTE}.rgb;
  vAnaxLocal = position;
  vAnaxSlot = ${GRID_ATTRIBUTE};
  vAnaxLight = ${SAMPLE_ATTRIBUTE};
  // A submerged plant's tint (ADR 0087); a mesh without the attribute reads white.
  vAnaxWater = u_plantWater > 0.5 ? ${WATER_ATTRIBUTE}.rgb : vec3(1.0);
  gl_Position = projectionMatrix * modelViewMatrix * local;
}`;

// From above: the colour the opaque pass draws (the material's colour, its picture and its vertex colours, display values as they are, with a
// plant's baked light as its own material applies it) and the top's height under the plane; a back face seen first is a solid the plane cuts where the
// pass over the plane found it open there too (`cutByPlane`; u_over, whose rows run north to south, read only where u_cut says it was drawn): the column
// reaches the plane. A masked material (a plant's leaves) is a sheet, not a solid's skin: either face is its surface.
// ADR 0087: while a caustic tier is drawn (CAUSTICS) a top under its region's water takes the caustic gain by the same chunk the structure and
// plant materials do (view3d-structure-caustics.js), at the texel's own footprint: the sun share from the content's sun page (`u_sunMap`) or a submerged
// plant's light split; the water shader is not touched, and a sampler-less field is as it was.
export const TOP_FRAGMENT = `
precision highp float;
uniform sampler2D map;
uniform vec3 diffuse;
uniform float u_hasMap;
uniform float u_hasColors;
uniform float u_plane;
uniform float u_cut;
uniform highp sampler2D u_over;
uniform float u_alphaTest;
uniform float u_plantLight;
uniform sampler2D u_sunMap;
uniform float u_hasSun;
${PLANT_LIGHT_GLSL}
${STRUCTURE_CAUSTIC_GLSL}
in float vZ;
in vec3 vWorld;
in vec2 vUv;
in vec4 vColor;
in vec3 vAnaxAmbient;
in vec3 vAnaxLocal;
in float vAnaxSlot;
in vec4 vAnaxLight;
in vec3 vAnaxWater;
layout(location = 0) out vec4 fragColor;
layout(location = 1) out vec4 fragPiece; // 1 where the top is a back face the plane does not cut (an open or inside-out piece), for the bottom pass
void main() {
  vec3 c = diffuse;
  float share = 0.0;
  if (u_hasMap > 0.5) {
    vec4 texel = texture(map, vUv);
    // A masked material (a plant's leaves, ADR 0080) has no surface where its picture is clear.
    if (u_alphaTest > 0.0 && texel.a < u_alphaTest) discard;
    c *= texel.rgb;
  }
  if (u_hasColors > 0.5) {
    if (u_plantLight > ${MODE_INSTANCE - 0.5}) {
      c *= anaxPlantLight(vColor.rgb, vAnaxAmbient, vAnaxLight, vAnaxWater);
#ifdef CAUSTICS
      share = anaxSunShareOf(vColor.rgb, vAnaxAmbient, vAnaxLight, vAnaxWater);
#endif
    }
    else if (u_plantLight > ${MODE_GRID - 0.5}) {
      vec4 sample_ = anaxGridSample(vAnaxLocal, vAnaxSlot);
      c *= anaxPlantLight(vColor.rgb, vAnaxAmbient, sample_, vAnaxWater);
#ifdef CAUSTICS
      share = anaxSunShareOf(vColor.rgb, vAnaxAmbient, sample_, vAnaxWater);
#endif
    }
    else c *= vColor.rgb;
  }
#ifdef CAUSTICS
  if (u_hasSun > 0.5) share = texture(u_sunMap, vUv).r;
  c = anaxCaustic(c, vWorld, share, max(length(dFdx(vWorld)), length(dFdy(vWorld))));
#endif
  bool back = !gl_FrontFacing && !(u_alphaTest > 0.0), cut = false;
  if (back && u_cut > 0.5) {
    vec4 over = texelFetch(u_over, ivec2(int(gl_FragCoord.x), ${FIELD_SIZE - 1} - int(gl_FragCoord.y)), 0);
    cut = over.r > over.g || over.a > 0.5;
  }
  fragColor = vec4(c, cut ? 0.0 : min(vZ - u_plane, 0.0));
  fragPiece = vec4(back && !cut ? 1.0 : 0.0);
}`;

// Over the plane, looking up from it (`cutByPlane`): the nearest back face (red) and front face (green) by `nearness`, the larger kept, and the back faces
// less the front ones (alpha, added up). One draw with blending and no depth test: every face over the plane counts. A masked material is no solid's skin.
const OVER_FRAGMENT = `
precision highp float;
uniform float u_plane;
uniform float u_alphaTest;
in float vZ;
out vec4 fragColor;
void main() {
  if (u_alphaTest > 0.0) discard;
  float near = 1.0 / (1.0 + max(vZ - u_plane, 0.0));
  fragColor = gl_FrontFacing ? vec4(0.0, near, 0.0, -1.0) : vec4(near, 0.0, 0.0, 1.0);
}`;

// From below: the bottom's height under the plane (a masked material's clear texels are not there either). A back face seen first means the solid is
// open underneath: the server cuts what lies under the terrain away (a box standing in the bed keeps no bottom where the ground
// covers it), so from below the camera looks into the solid and sees its top's underside; the column then reaches down to the field's floor (the bed
// ends the trace first). An earlier version took that underside for the bottom: a column as thin as a sheet, which the trace passed through (the hollow box).
// Only within FIELD_DEPTH of the floor (all of a field that deep; ADR 0076 amended 2026-12-21): an open piece that floats higher over a deep bed is a sheet.
// Nor where the top is itself the back of an open or inside-out piece (`u_piece`, the top pass's second target; amended 2026-12-22): that is no solid the
// ground cuts, and it ends at its own underside.
const BOTTOM_FRAGMENT = `
precision highp float;
uniform sampler2D map;
uniform float u_hasMap;
uniform float u_plane;
uniform float u_floor;
uniform float u_alphaTest;
uniform highp sampler2D u_piece;
in float vZ;
in vec2 vUv;
in vec4 vColor;
out vec4 fragColor;
void main() {
  if (u_hasMap > 0.5 && u_alphaTest > 0.0 && texture(map, vUv).a < u_alphaTest) discard;
  bool open = !gl_FrontFacing && !(u_alphaTest > 0.0) && vZ - u_plane + u_floor <= ${FIELD_DEPTH}.0
    && texelFetch(u_piece, ivec2(int(gl_FragCoord.x), ${FIELD_SIZE - 1} - int(gl_FragCoord.y)), 0).r < 0.5;
  fragColor = vec4(open ? -u_floor : vZ - u_plane, 0.0, 0.0, 1.0);
}`;

// The coarse cells: per FIELD_COARSE x FIELD_COARSE texels of a square, the highest top (red) and the lowest bottom (green) of the
// texels with a top, [EMPTY_TOP, EMPTY_BOTTOM] where none has one; the squares side by side as in the fine targets. The trace skips a cell its ray's
// heights across it miss.
const CELLS = FIELD_SIZE / FIELD_COARSE;
const COARSE_VERTEX = `
precision highp float;
in vec3 position;
void main() { gl_Position = vec4(position.xy, 0.0, 1.0); }`;
const COARSE_FRAGMENT = `
precision highp float;
precision highp sampler2D;
uniform sampler2D u_top;
uniform sampler2D u_bottom;
out vec4 fragColor;
void main() {
  ivec2 cell = ivec2(gl_FragCoord.xy);
  int level = cell.x / ${CELLS}, offset = level * ${FIELD_SIZE};
  ivec2 first = ivec2(cell.x - level * ${CELLS}, cell.y) * ${FIELD_COARSE};
  float hi = ${EMPTY_TOP}.0, lo = ${EMPTY_BOTTOM}.0;
  for (int j = 0; j < ${FIELD_COARSE}; j++) {
    for (int i = 0; i < ${FIELD_COARSE}; i++) {
      ivec2 q = first + ivec2(i, j);
      float top = texelFetch(u_top, ivec2(q.x + offset, q.y), 0).a;
      if (top > ${EMPTY_TOP / 2}.0) {
        hi = max(hi, top);
        lo = min(lo, texelFetch(u_bottom, ivec2(q.x + offset, ${FIELD_SIZE - 1} - q.y), 0).r);
      }
    }
  }
  fragColor = vec4(hi, lo, 0.0, 1.0);
}`;

/**
 * The passes' controller. `engine` is view3d-engine.js's. `adopt(root)` and `release(root)` follow the tiles' models (the structure meshes, for their
 * bounds); `frame(planes, eye, corners)` draws the fields for this frame: `planes` [{key, height, distance, water, range}] the water planes in view (`water`
 * the box of their water in view, grid metres; `range` the deepest depth range of its tiles), `eye` the camera (grid metres), `corners` its frustum's corner rays (grid axes). `sourceFor(height)`
 * gives {top, bottom, frame, box, height} for a plane drawn this frame, else null. `release()` frees the targets.
 */
export function createFieldPasses({THREE, engine, caustics = null}) {
  const {renderer, scene} = engine;
  const structures = new Set();
  const U = value => ({value});
  const white = new THREE.Color(1, 1, 1);
  // The plane's height and how far under it the field's floor lies.
  const shared = {u_plane: U(0), u_floor: U(FIELD_DEPTH)};
  const topMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: TOP_FRAGMENT, side: THREE.DoubleSide,
    uniforms: {...shared, map: U(null), diffuse: U(new THREE.Color()), u_hasMap: U(0), u_hasColors: U(0), u_alphaTest: U(0), u_cut: U(0), u_over: U(null), u_instanced: U(0),
      u_plantLight: U(MODE_NONE), u_plantWater: U(0), anaxLightGrid: U(null), anaxBoxMin: U(new THREE.Vector3()), anaxBoxSize: U(new THREE.Vector3(1, 1, 1)),
      anaxGridLayout: U(new THREE.Vector3(1, 1, 1)), anaxLocalRange: U(0), anaxPlantLightOn: plantLightUniforms.anaxPlantLightOn,
      u_sunMap: U(null), u_hasSun: U(0), ...(caustics?.uniforms ?? {})}});
  topMaterial.name = 'anax-field-top';
  caustics?.register(topMaterial);
  const bottomMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: BOTTOM_FRAGMENT, side: THREE.DoubleSide,
    uniforms: {...shared, map: U(null), u_hasMap: U(0), u_alphaTest: U(0), u_piece: U(null), u_instanced: U(0), u_plantWater: U(0)}});
  bottomMaterial.name = 'anax-field-bottom';
  const overMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: OVER_FRAGMENT, side: THREE.DoubleSide,
    uniforms: {...shared, u_alphaTest: U(0), u_instanced: U(0), u_plantWater: U(0)}, depthTest: false, depthWrite: false, blending: THREE.CustomBlending,
    blendEquation: THREE.MaxEquation, blendEquationAlpha: THREE.AddEquation, blendSrc: THREE.OneFactor, blendDst: THREE.OneFactor, blendSrcAlpha: THREE.OneFactor,
    blendDstAlpha: THREE.OneFactor});
  overMaterial.name = 'anax-field-over';
  // Each structure's own colour, picture, vertex colours, mask and instancing (the plants, ADR 0080), set as it is drawn with the override material.
  const bind = override => (r, s, c, geometry, object, group) => {
    const own = Array.isArray(object.material) ? object.material[group?.materialIndex ?? 0] : object.material;
    const u = override.uniforms;
    if (u.map) {
      u.map.value = own?.map ?? null;
      u.u_hasMap.value = own?.map ? 1 : 0;
    }
    u.u_alphaTest.value = own?.alphaTest ?? 0;
    u.u_instanced.value = object.isInstancedMesh ? 1 : 0;
    if (u.diffuse) u.diffuse.value.copy(own?.color ?? white);
    if (u.u_hasColors) u.u_hasColors.value = own?.vertexColors && geometry.getAttribute('color') ? 1 : 0;
    // A plant's baked light (ADR 0082): its own material's uniforms, read as its own shader reads them.
    // A structure's sun page, for the caustic gain on a top under the water.
    if (u.u_hasSun) {
      const sun = caustics?.sunOf(own) ?? null;
      u.u_sunMap.value = sun;
      u.u_hasSun.value = sun ? 1 : 0;
    }
    if (u.u_plantLight) {
      const light = own?.userData?.anaxPlantLight;
      u.u_plantLight.value = light?.mode ?? MODE_NONE;
      u.u_plantWater.value = light?.water ? 1 : 0;
      if (light) for (const name of ['anaxLightGrid', 'anaxBoxMin', 'anaxBoxSize', 'anaxGridLayout', 'anaxLocalRange']) u[name].value = light.uniforms[name].value;
      else u.anaxLightGrid.value = null;
    }
    override.uniformsNeedUpdate = true;
  };
  topMaterial.onBeforeRender = bind(topMaterial);
  bottomMaterial.onBeforeRender = bind(bottomMaterial);
  overMaterial.onBeforeRender = bind(overMaterial);
  const topCamera = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, FIELD_DEPTH);
  const bottomCamera = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, FIELD_DEPTH);
  // Looking up, its picture's up is south: its rows run north to south (the shader reads row n - 1 - j), its columns west to east as the top's.
  bottomCamera.quaternion.setFromAxisAngle(new THREE.Vector3(1, 0, 0), Math.PI);
  // The pass over the plane looks up as well, from just under it: its rows run as the bottom's.
  const overCamera = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, FIELD_DEPTH);
  overCamera.quaternion.setFromAxisAngle(new THREE.Vector3(1, 0, 0), Math.PI);
  for (const camera of [topCamera, bottomCamera, overCamera]) camera.layers.set(STRUCTURE_LAYER);
  const targets = [];
  const clear = new THREE.Color();
  let drawn = new Map(), texels = new Map(), nearTexels = new Map();
  const box3 = new THREE.Box3();

  // Two squares side by side: the near one in the left half, the far one in the right.
  const makeTarget = (format, {depthBuffer = true, count = 1} = {}) => {
    const t = new THREE.WebGLRenderTarget(2 * FIELD_SIZE, FIELD_SIZE, {type: THREE.HalfFloatType, format, minFilter: THREE.NearestFilter,
      magFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace, generateMipmaps: false, depthBuffer, count});
    return t;
  };
  // The top's second attachment, a byte a texel, marks the open and inside-out pieces (TOP_FRAGMENT's fragPiece).
  const makeTop = () => {
    const t = makeTarget(THREE.RGBAFormat, {count: 2});
    t.textures[1].format = THREE.RedFormat;
    t.textures[1].type = THREE.UnsignedByteType;
    return t;
  };
  const slot = k => (targets[k] ??= {top: makeTop(), bottom: makeTarget(THREE.RedFormat), coarse: new THREE.WebGLRenderTarget(2 * CELLS,
    CELLS, {type: THREE.HalfFloatType, format: THREE.RGFormat, minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace,
      generateMipmaps: false, depthBuffer: false})});
  // What the pass over the plane draws into, made at its first use: one for every plane, read by the top pass that follows it.
  let over = null, overs = 0;
  // The coarse cells' pass, made at its first use: one triangle over the target.
  let coarsePass = null;
  function coarse() {
    if (!coarsePass) {
      const geometry = new THREE.BufferGeometry();
      geometry.setAttribute('position', new THREE.Float32BufferAttribute([-1, -1, 0, 3, -1, 0, -1, 3, 0], 3));
      const material = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: COARSE_VERTEX, fragmentShader: COARSE_FRAGMENT,
        uniforms: {u_top: {value: null}, u_bottom: {value: null}}, depthTest: false, depthWrite: false});
      material.name = 'anax-field-coarse';
      const mesh = new THREE.Mesh(geometry, material);
      mesh.frustumCulled = false;
      mesh.layers.set(STRUCTURE_LAYER); // drawn with the top camera, which sees that layer alone
      const own = new THREE.Scene();
      own.add(mesh);
      coarsePass = {scene: own, material, geometry, mesh};
    }
    return coarsePass;
  }
  function drawCoarse(target) {
    coarse();
    coarsePass.material.uniforms.u_top.value = target.top.texture;
    coarsePass.material.uniforms.u_bottom.value = target.bottom.texture;
    renderer.setRenderTarget(target.coarse);
    renderer.render(coarsePass.scene, topCamera);
  }

  /** The grid boxes of the structure meshes shown now. */
  function boxes() {
    const out = [], origin = engine.origin;
    for (const mesh of structures) {
      let shown = true;
      for (let o = mesh; o; o = o.parent) if (!o.visible) { shown = false; break; }
      if (!shown || !mesh.geometry) continue;
      // An instanced mesh's box covers its copies (the plants, ADR 0080); its geometry's is one model's, at the node's corner.
      if (mesh.isInstancedMesh) {
        if (!mesh.boundingBox) mesh.computeBoundingBox();
        box3.copy(mesh.boundingBox).applyMatrix4(mesh.matrixWorld);
      }
      else {
        if (!mesh.geometry.boundingBox) mesh.geometry.computeBoundingBox();
        box3.copy(mesh.geometry.boundingBox).applyMatrix4(mesh.matrixWorld);
      }
      out.push({x0: box3.min.x + origin.x, y0: box3.min.y + origin.y, z0: box3.min.z, x1: box3.max.x + origin.x, y1: box3.max.y + origin.y, z1: box3.max.z});
    }
    return out;
  }

  function clearTarget(target, value) {
    target.scissorTest = false;
    target.viewport.set(0, 0, 2 * FIELD_SIZE, FIELD_SIZE);
    renderer.setRenderTarget(target);
    renderer.setClearColor(clear.setRGB(value, value, value), value);
    renderer.clear(true, true, true);
  }
  // One square into its half of the target (level 0 left, 1 right), from `from` (grid height) along the camera's look `depth` metres.
  function draw(target, camera, material, frame, from, level, depth) {
    const half = frame.n * frame.texel / 2, origin = engine.origin;
    camera.left = -half; camera.right = half; camera.top = half; camera.bottom = -half;
    camera.near = 0; camera.far = depth;
    camera.updateProjectionMatrix();
    const cx = frame.x0 + half - origin.x, cy = frame.y0 + half - origin.y;
    camera.position.set(cx, cy, from);
    camera.updateMatrixWorld(true);
    target.viewport.set(level * FIELD_SIZE, 0, FIELD_SIZE, FIELD_SIZE);
    target.scissor.set(level * FIELD_SIZE, 0, FIELD_SIZE, FIELD_SIZE);
    target.scissorTest = true;
    renderer.setRenderTarget(target);
    scene.overrideMaterial = material;
    renderer.render(scene, camera);
    scene.overrideMaterial = null;
    target.scissorTest = false;
  }

  return {
    adopt(root) { root.traverse(mesh => { if (mesh.isMesh && mesh.userData.anaxStructure) structures.add(mesh); }); },
    release(root) { root?.traverse(mesh => { structures.delete(mesh); }); },
    get structures() { return structures.size; },
    /**
     * The fields' programs at a caustic tier's code (0 for none), as entries for view3d-programs.js. The pass over the plane's is among them though not every
     * view draws it: a structure may cross a plane as soon as the camera moves.
     */
    programEntries(code) {
      const {mesh} = coarse();
      return [{key: 'field-top', material: topMaterial, mesh, defines: code ? {CAUSTICS: code} : {}}, {key: 'field-bottom', material: bottomMaterial, mesh, defines: {}},
        {key: 'field-over', material: overMaterial, mesh, defines: {}},
        {key: 'field-coarse', material: coarsePass.material, mesh, defines: {}}];
    },
    /** The planes drawn this frame: [{height, levels: [{x0, y0, texel, n}] (near first), box}] (grid metres). */
    get fields() { return [...drawn.values()].map(f => ({height: f.height, levels: f.levels.map(l => ({...l})), box: {...f.box}})); },
    get count() { return drawn.size; },
    get targets() { return targets.length; },
    /** The planes for which what stands over the plane was drawn last frame (those a structure crosses). */
    get overs() { return overs; },
    /** `pixel`: the metres a pixel spans per metre of distance (2 tan(fov / 2) / the drawing buffer's height). */
    frame(planes, eye, corners, pixel) {
      const next = new Map(), all = structures.size ? boxes() : [];
      const chosen = [...planes].sort((a, b) => a.distance - b.distance || a.key - b.key);
      const nextTexels = new Map(), nextNear = new Map();
      const forward = corners.reduce((sum, d) => [sum[0] + d[0], sum[1] + d[1]], [0, 0]);
      let k = 0;
      overs = 0;
      for (const plane of chosen) {
        if (k >= FIELD_PLANES || !all.length) break;
        const area = plane.water ? overlap(plane.water, footprint(eye, corners, plane.height)) : null;
        if (!area) continue;
        const far = fieldFrame(area, texels.get(plane.key) ?? null);
        const near = nearFrame(eye, forward, plane.height, pixel, far, nearTexels.get(plane.key) ?? null);
        const levels = near ? [near, far] : [far];
        const depth = fieldDepth(plane.range), box = structureBox(all, levels, plane.height, depth);
        if (!box) continue;
        nextTexels.set(plane.key, far.texel);
        if (near) nextNear.set(plane.key, near.texel);
        const target = slot(k++);
        shared.u_plane.value = plane.height;
        shared.u_floor.value = depth;
        // What stands over the plane, where a structure crosses it: which columns the plane cuts (ADR 0076 amended 2026-12-22).
        const cut = crossesPlane(all, levels, plane.height);
        topMaterial.uniforms.u_cut.value = cut ? 1 : 0;
        if (cut) {
          over ??= makeTarget(THREE.RGBAFormat, {depthBuffer: false});
          overs++;
          clearTarget(over, 0);
          const from = plane.height - FIELD_FLUSH, reach = all.reduce((most, b) => Math.max(most, b.z1), plane.height) - from + 1;
          levels.forEach((frame, level) => draw(over, overCamera, overMaterial, frame, from, level, reach));
        }
        topMaterial.uniforms.u_over.value = over?.texture ?? null;
        clearTarget(target.top, EMPTY_TOP);
        levels.forEach((frame, level) => draw(target.top, topCamera, topMaterial, frame, plane.height, level, depth));
        // The bottoms after both squares' tops, which they read.
        bottomMaterial.uniforms.u_piece.value = target.top.textures[1];
        clearTarget(target.bottom, -depth);
        levels.forEach((frame, level) => draw(target.bottom, bottomCamera, bottomMaterial, frame, plane.height - depth, level, depth));
        drawCoarse(target);
        next.set(planeKey(plane.height), {height: plane.height, levels, box, top: target.top.texture, bottom: target.bottom.texture, coarse: target.coarse.texture});
      }
      if (k) renderer.setRenderTarget(null);
      drawn = next;
      texels = nextTexels;
      nearTexels = nextNear;
    },
    sourceFor(height) { return drawn.get(planeKey(height)) ?? null; },
    /**
     * The field drawn last frame for the plane at `height`, read back for checks (slow: two whole-target reads): {height, levels, box, top(level, i, j),
     * bottom(level, i, j), colour(level, i, j)} in view3d-water.js's traceField form (grid heights; the top -Infinity where nothing stands, the bottom
     * the field's floor where nothing is seen from below), or null. Its coarse cells are worked out from its texels as the coarse pass does.
     */
    read(height) {
      const f = drawn.get(planeKey(height));
      if (!f) return null;
      const k = [...drawn.keys()].indexOf(planeKey(height)), t = targets[k];
      const w = 2 * FIELD_SIZE, h = FIELD_SIZE, half = THREE.DataUtils.fromHalfFloat;
      const top = new Uint16Array(w * h * 4), bottom = new Float32Array(w * h * 4);
      renderer.readRenderTargetPixels(t.top, 0, 0, w, h, top);
      // A one-channel half-float target is not readable as itself everywhere (SwiftShader); RGBA as floats is, from any float colour buffer.
      const gl = renderer.getContext(), previous = renderer.getRenderTarget();
      renderer.setRenderTarget(t.bottom);
      gl.readPixels(0, 0, w, h, gl.RGBA, gl.FLOAT, bottom);
      renderer.setRenderTarget(previous);
      const n = FIELD_SIZE, at = (level, i, j) => j * w + i + level * n;
      return {height: f.height, levels: f.levels.map(l => ({...l})), box: {...f.box},
        top: (level, i, j) => { const v = half(top[4 * at(level, i, j) + 3]); return v <= EMPTY_TOP / 2 ? -Infinity : f.height + v; },
        bottom: (level, i, j) => f.height + bottom[4 * at(level, i, n - 1 - j)],
        colour: (level, i, j) => [0, 1, 2].map(c => half(top[4 * at(level, i, j) + c]))};
    },
    release() {
      for (const t of targets) { t.top.dispose(); t.bottom.dispose(); t.coarse.dispose(); }
      targets.length = 0;
      over?.dispose();
      over = null;
      topMaterial.uniforms.u_over.value = bottomMaterial.uniforms.u_piece.value = null;
      drawn = new Map();
    },
    dispose() { this.release(); caustics?.unregister(topMaterial); topMaterial.dispose(); bottomMaterial.dispose(); overMaterial.dispose(); coarsePass?.material.dispose(); coarsePass?.geometry.dispose(); },
  };
}
