// The structure fields (ADR 0076 amended). For each water plane in view (nearest first, at most FIELD_PLANES a frame) the page draws the
// submerged structures (the tiles' structure meshes, on their own camera layer) straight down from the plane and straight up from the field's depth under it,
// orthographically, over the plane's water in view: a square of FIELD_SIZE texels a side holding, per texel, the colour seen from above and the top and
// bottom heights of what stands there under the plane (relative to it). Where the first surface seen from above is a back face and a solid is also open
// at the plane from the other side (`cutByPlane`), the column is cut by the plane (a post standing out of the water), and its top is the plane; any other
// back face is an open or inside-out piece, held at its own height. The water's shader traces its bent ray through the field (`traceField` of
// view3d-water.js) with the bed, the nearer hit winning, instead of marching the screen's depth for structures, which lost them behind
// occluders and off the screen and broke them into shards as the camera moved.
//
// A texel holds up to two solids (amended 2026-12-22): of the stretches of open water between the things over one another there, the tallest is found and
// kept (`gapIn`, `opensAt`), so that a fish over a coral and a platform over a city are two, with water between them. What lies on one side of it is one
// solid: a third thing is joined to its neighbour over the shorter stretch, and marked, so that the trace asks the screen's depth about it (`doubted`). It
// takes three more draws of the structures: how many solids hold each of FIELD_SAMPLES heights of the column (one draw, added up), then what is seen down
// and up from a height in that water, which gives the lower solid's top and colour and the upper's underside exactly. All of a square is drawn into one
// shared set of targets of a square's size; a plane keeps its colours and one texture of heights (`columns`), which the trace reads once a texel.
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

/** The heights a texel or a coarse cell without a solid holds (relative to the plane): its top under anything, its bottom over anything. */
export const EMPTY_TOP = -1e4, EMPTY_BOTTOM = 1e4;

/**
 * The tallest stretch of open water in a texel's column (ADR 0076 amended 2026-12-22). FIELD_SAMPLES heights, evenly down from the column's top to its
 * lowest face, each have a count of the solids that hold them: the front faces over the height less the back ones (seen from above; the pass that draws
 * them adds up +1 and -1), with those the plane cuts. The same count from below is that less the whole column's. A height is in open water where the two
 * do not agree that something holds it (both over 0: inside a solid, also one with others inside it; both under 0: inside an inside-out one); an open
 * sheet of the build shifts one of the two counts alone, so among those the least count from above is the water. The longest run of it is the stretch, and
 * a height near its middle is where the passes that follow look down and up from. Stretches shorter than FIELD_GAP (metres) are not kept.
 */
export const FIELD_SAMPLES = 15, FIELD_GAP = 0.25;
/** The height of sample `k` of a column from `top` down to `low`. */
export const sampleHeight = (top, low, k) => top - (top - low) * (k + 0.5) / FIELD_SAMPLES;
/**
 * The stretch of open water of a column from `top` to its lowest face `low`: {at, count, highest, lowest, unpaired}, a height in it and the count
 * there, the highest and the lowest sample in such water, and whether the column's faces do not pair up, or null. `counts` holds the FIELD_SAMPLES counts
 * and then the whole column's; `start` how many solids the plane cuts there.
 */
export function gapIn(counts, start, top, low) {
  if (!(top - low > FIELD_GAP)) return null;
  const count = k => start + counts[k], open = k => count(k) * (count(k) - count(FIELD_SAMPLES)) <= 0;
  let least = Infinity, best = 0, middle = -1, run = 0, first = -1, last = -1;
  for (let k = 0; k < FIELD_SAMPLES; k++) if (open(k)) least = Math.min(least, count(k));
  for (let k = 0; k < FIELD_SAMPLES; k++) {
    run = open(k) && count(k) === least ? run + 1 : 0;
    if (run) { last = k; if (first < 0) first = k; }
    if (run > best) { best = run; middle = k - (run >> 1); }
  }
  if (!best) return null;
  const [at, highest, lowest] = [middle, first, last].map(k => sampleHeight(top, low, k));
  return {at, count: least, highest, lowest, unpaired: count(FIELD_SAMPLES) !== 0};
}
/**
 * Whether the water around the height `gapIn` gave parts the column in two: `under` says that the nearest face over it is an underside (a back face seen
 * from above), `over` that the nearest below it is a top, `height` is the distance between them, `count` the solids said to hold it. An underside over a
 * top is open water. The other way round is the inside of a solid. Two of a kind (an open or inside-out piece on one side) are believed where nothing is
 * said to hold the height.
 */
export const opensAt = (under, over, height, count) => height >= FIELD_GAP && (count > 0 ? under && over : under || over);
/**
 * How far a solid the field holds is doubted: null where it is not, else the share of its height kept where the screen cannot say (the trace asks the
 * opaque pass's depth first: `soundAt` of view3d-water.js). It is doubted where it joins several things: a sample of `gap` in open water lies past the
 * face it ends at (`layer` 0, the upper, over its `bottom`; 1, the lower, under its `top`), or water was found and does not part the column (`two`
 * false). What is kept is then the stretch to the first such sample, from its top (the upper) or its bottom (the lower): a pole is at most a sample's step
 * long. All of it is kept where solids are said to hold the water found (`gap.count`): a build the ground cuts has such counts too. Doubted as well is a
 * solid over FIELD_TALL metres tall, down to the column's lowest face (`low`; its bottom may be the field's floor), that could be a mistake that tall: one with at most two of the eight texels around it holding its middle (`beside`),
 * not kept, and one in a column without open water (`gap` null) or whose faces do not pair up (`gap.unpaired`: a texel on an edge that holds one of a
 * thing's two faces, or a build the ground cuts), kept whole.
 */
export const FIELD_TALL = 24;
export function doubted(gap, two, layer, {top, bottom}, beside, low = bottom) {
  if (gap && (!two || (layer === 0 ? gap.highest > bottom : gap.lowest < top))) {
    const kept = layer === 0 ? top - gap.highest : gap.lowest - bottom;
    return !two && gap.count > 0 ? 1 : Math.min(Math.max(kept / Math.max(top - bottom, 1e-3), 0), 1);
  }
  if (!(top - Math.max(bottom, low) > FIELD_TALL)) return null;
  return beside <= 2 ? 0 : !gap || gap.unpaired ? 1 : null;
}
/**
 * One texel's column as the passes draw it, for the tests: `faces` [[height, side]] what a vertical line there crosses under the plane (heights relative to
 * it; side 1 a front face seen from above, -1 a back one, 0 a masked sheet), `over` the same over the plane, `floor` how deep the field sees, `beside` as
 * for `doubted`. Returns its solids from above, [{top, bottom, kept}] (`kept` as `doubted` gives it).
 */
export function columnOf(faces, {over = [], floor = FIELD_DEPTH, beside = 8} = {}) {
  if (!faces.length) return [];
  const down = [...faces].sort((a, b) => b[0] - a[0]), above = over.filter(f => f[1]), sum = above.reduce((s, f) => s + f[1], 0);
  const nearest = side => Math.max(0, ...above.filter(f => f[1] === side).map(f => nearness(f[0])));
  const cut = down[0][1] < 0 && cutByPlane(nearest(1), nearest(-1), sum), start = cut ? Math.max(sum, 1) : 0;
  const top = cut ? 0 : down[0][0], low = down.at(-1), countOver = z => down.reduce((s, f) => s + (f[0] > z ? f[1] : 0), 0);
  const gap = gapIn([...Array.from({length: FIELD_SAMPLES}, (_, k) => countOver(sampleHeight(top, low[0], k))), countOver(-Infinity)], start, top, low[0]);
  const under = gap && down.filter(f => f[0] >= gap.at).at(-1), next = gap && down.find(f => f[0] < gap.at);
  const two = Boolean(under && next && opensAt(under[1] <= 0, next[1] >= 0, under[0] - next[0], gap.count));
  const piece = two ? next[1] < 0 : down[0][1] < 0 && !cut;
  const bottom = low[1] > 0 && low[0] + floor <= FIELD_DEPTH && !piece ? -floor : low[0];
  const solids = two ? [{top, bottom: under[0]}, {top: next[0], bottom}] : [{top, bottom}];
  return solids.map((solid, layer) => ({...solid, kept: doubted(gap, two, layer, solid, beside, low[0])}));
}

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

/** The most solids the plane is said to cut at a texel (the mark's byte holds more, 255 being a piece's). */
const MOST_CUT = 100;
// From above: the colour the opaque pass draws (the material's colour, its picture and its vertex colours, display values as they are, with a
// plant's baked light as its own material applies it) and the top's height under the plane; a back face seen first is a solid the plane cuts where the
// pass over the plane found it open there too (`cutByPlane`; u_over, whose rows run north to south, read only where u_cut says it was drawn): the column
// reaches the plane. A masked material (a plant's leaves) is a sheet, not a solid's skin: either face is its surface.
// Drawn a second time from the water a texel keeps (u_under, the gap pass's heights in the same sampler; into the targets' upper half, row u_row on), it
// gives the second solid's.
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
uniform float u_under;
uniform int u_row;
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
layout(location = 1) out vec4 fragMark; // 1 where the top is a back face the plane does not cut (an open or inside-out piece), else the solids it cuts / 255
void main() {
  if (u_under > 0.5 && !(vZ - u_plane < texelFetch(u_over, ivec2(gl_FragCoord.xy) - ivec2(0, u_row), 0).r)) discard;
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
  float solids = 0.0;
  if (back && u_cut > 0.5 && u_under < 0.5) {
    vec4 over = texelFetch(u_over, ivec2(int(gl_FragCoord.x), ${FIELD_SIZE - 1} - int(gl_FragCoord.y)), 0);
    cut = over.r > over.g || over.a > 0.5;
    solids = clamp(over.a, 1.0, ${MOST_CUT}.0);
  }
  fragColor = vec4(c, cut ? 0.0 : min(vZ - u_plane, 0.0));
  fragMark = vec4(back ? (cut ? solids / 255.0 : 1.0) : 0.0);
}`;

// Over the plane, looking up from it (`cutByPlane`): the nearest back face (red) and front face (green) by `nearness`, the larger kept, and the back faces
// less the front ones (alpha, added up). One draw with blending and no depth test: every face over the plane counts. A masked material is no solid's skin.
const OVER_FRAGMENT = `
precision highp float;
uniform float u_plane;
uniform float u_alphaTest;
in float vZ;
layout(location = 0) out vec4 fragColor;
layout(location = 1) out vec4 fragNone; // the counting pass's second target, whose first this pass borrows
void main() {
  if (u_alphaTest > 0.0) discard;
  fragNone = vec4(0.0);
  float near = 1.0 / (1.0 + max(vZ - u_plane, 0.0));
  fragColor = gl_FrontFacing ? vec4(0.0, near, 0.0, -1.0) : vec4(near, 0.0, 0.0, 1.0);
}`;

// From below: the height under the plane of the lowest face (a masked material's clear texels are not there either), and whether it is an underside: a back
// face seen first means the solid is open underneath (COLUMNS_FRAGMENT says what becomes of it). Held in one half float: the height as it is where it is an
// underside (0 or less), else 1 less it (1 or more). Drawn a second time from the water a texel keeps (u_under, the gap pass's heights; into the targets'
// upper half, row u_row on), it gives the first solid's.
const BOTTOM_FRAGMENT = `
precision highp float;
uniform sampler2D map;
uniform float u_hasMap;
uniform float u_plane;
uniform float u_alphaTest;
uniform float u_under;
uniform int u_row;
uniform highp sampler2D u_gap;
in float vZ;
in vec2 vUv;
in vec4 vColor;
out vec4 fragColor;
void main() {
  if (u_hasMap > 0.5 && u_alphaTest > 0.0 && texture(map, vUv).a < u_alphaTest) discard;
  float z = min(vZ - u_plane, 0.0);
  if (u_under > 0.5) {
    float at = texelFetch(u_gap, ivec2(int(gl_FragCoord.x), ${FIELD_SIZE - 1} + u_row - int(gl_FragCoord.y)), 0).r;
    if (!(at > ${EMPTY_TOP / 2}.0 && z >= at)) discard;
  }
  fragColor = vec4(!gl_FrontFacing && !(u_alphaTest > 0.0) ? 1.0 - z : z, 0.0, 0.0, 1.0);
}`;

// The counts of `gapIn`, in one draw without a depth test, added up: each face under the plane counts, 1 for a front face (seen from above) and -1 for a
// back one, at the samples it lies over, and at the last count always. Two counts a channel, the second 64 times over: a half float holds whole numbers
// to 2048, so counts to 31 either way (a column that crosses more may be miscounted: it then keeps its streak, as before). A masked material is no solid's skin.
const COUNT_FRAGMENT = `
precision highp float;
uniform float u_plane;
uniform float u_alphaTest;
uniform highp sampler2D u_top;
uniform highp sampler2D u_low;
in float vZ;
layout(location = 0) out vec4 fragFirst;
layout(location = 1) out vec4 fragSecond;
void main() {
  if (u_alphaTest > 0.0) discard;
  ivec2 t = ivec2(gl_FragCoord.xy);
  float z = vZ - u_plane, top = texelFetch(u_top, t, 0).a, low = texelFetch(u_low, ivec2(t.x, ${FIELD_SIZE - 1} - t.y), 0).r;
  low = low > 0.5 ? 1.0 - low : low;
  // Which sample (sampleHeight) is the first under the face: those from it on are.
  float first = (top - z) * ${FIELD_SAMPLES}.0 / max(top - low, 1.0e-3) - 0.5, way = gl_FrontFacing ? 1.0 : -1.0;
  const vec4 K = vec4(0.0, 1.0, 2.0, 3.0);
  fragFirst = way * (step(first, K) + 64.0 * step(first, K + 4.0));
  fragSecond = way * (step(first, K + 8.0) + 64.0 * vec4(step(first, K.xyz + 12.0), 1.0));
}`;

// A pass over a whole target: one triangle, no depth.
const FULL_VERTEX = `
precision highp float;
in vec3 position;
void main() { gl_Position = vec4(position.xy, 0.0, 1.0); }`;

// `gapIn`: the height in the tallest open water of each texel's column (red; EMPTY_TOP none), the count of solids there with 64 more where the column's faces
// do not pair up (green), and the highest and the lowest sample in such water (blue, alpha).
const GAP_FRAGMENT = `
precision highp float;
precision highp int;
precision highp sampler2D;
uniform sampler2D u_top;
uniform sampler2D u_mark;
uniform sampler2D u_low;
uniform sampler2D u_first;
uniform sampler2D u_second;
out vec4 fragColor;
void main() {
  ivec2 t = ivec2(gl_FragCoord.xy);
  fragColor = vec4(${EMPTY_TOP}.0, 0.0, 0.0, 1.0);
  float top = texelFetch(u_top, t, 0).a, low = texelFetch(u_low, ivec2(t.x, ${FIELD_SIZE - 1} - t.y), 0).r;
  low = low > 0.5 ? 1.0 - low : low;
  if (!(top > ${EMPTY_TOP / 2}.0 && top - low > ${FIELD_GAP})) return;
  float mark = texelFetch(u_mark, t, 0).r, start = mark > 0.75 ? 0.0 : floor(mark * 255.0 + 0.5);
  vec4 a = texelFetch(u_first, t, 0), b = texelFetch(u_second, t, 0), aHigh = floor(a / 64.0 + 0.5), bHigh = floor(b / 64.0 + 0.5);
  a -= 64.0 * aHigh;
  b -= 64.0 * bHigh;
  float counts[16] = float[16](a.x, a.y, a.z, a.w, aHigh.x, aHigh.y, aHigh.z, aHigh.w, b.x, b.y, b.z, b.w, bHigh.x, bHigh.y, bHigh.z, bHigh.w);
  float least = 1.0e6;
  for (int k = 0; k < ${FIELD_SAMPLES}; k++) {
    float count = start + counts[k];
    if (count * (count - start - counts[${FIELD_SAMPLES}]) <= 0.0) least = min(least, count);
  }
  int best = 0, middle = -1, run = 0, first = -1, last = -1;
  for (int k = 0; k < ${FIELD_SAMPLES}; k++) {
    float count = start + counts[k];
    run = count == least && count * (count - start - counts[${FIELD_SAMPLES}]) <= 0.0 ? run + 1 : 0;
    if (run > 0) { last = k; if (first < 0) first = k; }
    if (run > best) { best = run; middle = k - run / 2; }
  }
  if (best == 0) return;
  vec3 heights = top - (top - low) * (vec3(middle, first, last) + 0.5) / ${FIELD_SAMPLES}.0;
  fragColor = vec4(heights.x, least + (start + counts[${FIELD_SAMPLES}] != 0.0 ? 64.0 : 0.0), heights.yz);
}`;

// A square's columns: the first solid's top and bottom (red, green) and the second's (blue, alpha), relative to the plane; EMPTY_TOP and EMPTY_BOTTOM for
// none. Two where the water found parts them (`opensAt`; u_layers says the passes for it were drawn).
// The last solid's bottom: a solid open underneath reaches down to the field's floor. The server cuts what lies under the terrain away (a
// box standing in the bed keeps no bottom where the ground covers it), so from below the camera looks into the solid and sees its top's underside (the bed
// ends the trace first). An earlier version took that underside for the bottom: a column as thin as a sheet, which the trace passed through (the hollow box).
// Only within FIELD_DEPTH of the floor (all of a field that deep; ADR 0076 amended 2026-12-21): an open piece that floats higher over a deep bed is a sheet.
// Nor where that solid's top is itself the back of an open or inside-out piece (the top pass's mark; amended 2026-12-22): that is no solid the ground cuts,
// and it ends at its own underside.
const COLUMNS_FRAGMENT = `
precision highp float;
precision highp int;
precision highp sampler2D;
uniform sampler2D u_top;
uniform sampler2D u_mark;
uniform sampler2D u_low;
uniform sampler2D u_gap;
uniform float u_floor;
uniform float u_layers;
uniform int u_column; // the square's first column in the target
out vec4 fragColor;
void main() {
  ivec2 t = ivec2(gl_FragCoord.xy) - ivec2(u_column, 0), up = ivec2(0, ${FIELD_SIZE}), below = ivec2(t.x, ${FIELD_SIZE - 1} - t.y);
  fragColor = vec4(${EMPTY_TOP}.0, ${EMPTY_BOTTOM}.0, ${EMPTY_TOP}.0, ${EMPTY_BOTTOM}.0);
  float top = texelFetch(u_top, t, 0).a;
  if (!(top > ${EMPTY_TOP / 2}.0)) return;
  float mark = texelFetch(u_mark, t, 0).r, low = texelFetch(u_low, below, 0).r, bottom = 0.0, second = 0.0;
  bool two = false;
  if (u_layers > 1.5) {
    vec2 gap = texelFetch(u_gap, t, 0).rg;
    second = texelFetch(u_top, t + up, 0).a;
    if (gap.r > ${EMPTY_TOP / 2}.0 && second > ${EMPTY_TOP / 2}.0) {
      float mark2 = texelFetch(u_mark, t + up, 0).r;
      bottom = texelFetch(u_low, below + up, 0).r;
      bool under = bottom < 0.5, over = mark2 < 0.5;
      bottom = under ? bottom : 1.0 - bottom;
      two = bottom - second >= ${FIELD_GAP} && ((gap.g > 32.0 ? gap.g - 64.0 : gap.g) > 0.5 ? under && over : under || over);
      if (two) mark = mark2;
    }
  }
  bool open = low > 0.5;
  low = open ? 1.0 - low : low;
  if (open && low + u_floor <= ${FIELD_DEPTH}.0 && mark < 0.75) low = -u_floor;
  fragColor = two ? vec4(top, min(bottom, top), second, min(low, second)) : vec4(top, min(low, top), fragColor.ba);
}`;

// A square's colours into the plane's own texture (bytes a channel, as the opaque pass's target holds them), and in alpha how far the solid is doubted
// (`doubted`): 1 it is not, else the share of its height kept where the screen cannot say, of 254 / 255.
const COLOUR_FRAGMENT = `
precision highp float;
precision highp int;
precision highp sampler2D;
uniform sampler2D u_top;
uniform sampler2D u_low;
uniform sampler2D u_gap;
uniform sampler2D u_columns;
uniform float u_layers;
uniform int u_column; // the square's first column in the target
out vec4 fragColor;
void main() {
  ivec2 at = ivec2(gl_FragCoord.xy), t = ivec2(at.x - u_column, at.y);
  int layer = t.y / ${FIELD_SIZE};
  float kept = 1.0;
  if (u_layers > 1.5) {
    vec4 gap = texelFetch(u_gap, ivec2(t.x, t.y - layer * ${FIELD_SIZE}), 0), c = texelFetch(u_columns, ivec2(at.x, t.y - layer * ${FIELD_SIZE}), 0);
    vec2 own = layer == 0 ? c.rg : c.ba;
    float low = texelFetch(u_low, ivec2(t.x, ${FIELD_SIZE - 1} - t.y + layer * ${FIELD_SIZE}), 0).r, foot = max(own.y, low > 0.5 ? 1.0 - low : low);
    bool found = gap.r > ${EMPTY_TOP / 2}.0, two = c.b > ${EMPTY_TOP / 2}.0, unpaired = gap.g > 32.0;
    float count = unpaired ? gap.g - 64.0 : gap.g;
    if (found && (!two || (layer == 0 ? gap.b > c.g : gap.a < c.b))) {
      kept = 254.0 / 255.0 * (!two && count > 0.5 ? 1.0 : clamp((layer == 0 ? own.x - gap.b : gap.a - own.y) / max(own.x - own.y, 1.0e-3), 0.0, 1.0));
    } else if (own.x - foot > ${FIELD_TALL}.0) {
      float middle = 0.5 * (own.x + foot);
      int beside = -1; // the texel itself is counted
      for (int j = -1; j <= 1; j++) for (int i = -1; i <= 1; i++) {
        ivec2 q = ivec2(t.x + i, t.y - layer * ${FIELD_SIZE} + j);
        if (any(lessThan(q, ivec2(0))) || any(greaterThanEqual(q, ivec2(${FIELD_SIZE})))) continue;
        vec4 n = texelFetch(u_columns, q + ivec2(u_column, 0), 0);
        if ((middle <= n.r && middle >= n.g) || (middle <= n.b && middle >= n.a)) beside++;
      }
      if (beside <= 2) kept = 0.0;
      else if (unpaired || !found) kept = 254.0 / 255.0;
    }
  }
  fragColor = vec4(texelFetch(u_top, t, 0).rgb, kept);
}`;

// The coarse cells: per FIELD_COARSE x FIELD_COARSE texels of a square, the highest top and the lowest bottom of the texels' first solids
// (red, green) and of their second (blue, alpha), [EMPTY_TOP, EMPTY_BOTTOM] where none has one; the squares side by side as in the fine targets. The trace
// skips a cell its ray's heights across it miss, which they do in the water between the two.
const CELLS = FIELD_SIZE / FIELD_COARSE;
const COARSE_FRAGMENT = `
precision highp float;
precision highp sampler2D;
uniform sampler2D u_columns;
out vec4 fragColor;
void main() {
  ivec2 first = ivec2(gl_FragCoord.xy) * ${FIELD_COARSE};
  vec4 cell = vec4(${EMPTY_TOP}.0, ${EMPTY_BOTTOM}.0, ${EMPTY_TOP}.0, ${EMPTY_BOTTOM}.0);
  for (int j = 0; j < ${FIELD_COARSE}; j++) {
    for (int i = 0; i < ${FIELD_COARSE}; i++) {
      vec4 c = texelFetch(u_columns, first + ivec2(i, j), 0);
      cell = vec4(max(cell.r, c.r), min(cell.g, c.g), max(cell.b, c.b), min(cell.a, c.a));
    }
  }
  fragColor = cell;
}`;

/**
 * The passes' controller. `engine` is view3d-engine.js's. `adopt(root)` and `release(root)` follow the tiles' models (the structure meshes, for their
 * bounds); `frame(planes, eye, corners)` draws the fields for this frame: `planes` [{key, height, distance, water, range}] the water planes in view (`water`
 * the box of their water in view, grid metres; `range` the deepest depth range of its tiles), `eye` the camera (grid metres), `corners` its frustum's corner rays (grid axes). `sourceFor(height)`
 * gives {colours, columns, coarse, levels, box, height} for a plane drawn this frame, else null. `release()` frees the targets.
 */
export function createFieldPasses({THREE, engine, caustics = null}) {
  const {renderer, scene} = engine;
  const structures = new Set();
  const U = value => ({value});
  const white = new THREE.Color(1, 1, 1);
  // The plane's height and how far under it the field's floor lies.
  const shared = {u_plane: U(0), u_floor: U(FIELD_DEPTH)};
  const topMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: TOP_FRAGMENT, side: THREE.DoubleSide,
    uniforms: {...shared, map: U(null), diffuse: U(new THREE.Color()), u_hasMap: U(0), u_hasColors: U(0), u_alphaTest: U(0), u_cut: U(0), u_under: U(0), u_row: U(FIELD_SIZE), u_over: U(null), u_instanced: U(0),
      u_plantLight: U(MODE_NONE), u_plantWater: U(0), anaxLightGrid: U(null), anaxBoxMin: U(new THREE.Vector3()), anaxBoxSize: U(new THREE.Vector3(1, 1, 1)),
      anaxGridLayout: U(new THREE.Vector3(1, 1, 1)), anaxLocalRange: U(0), anaxPlantLightOn: plantLightUniforms.anaxPlantLightOn,
      u_sunMap: U(null), u_hasSun: U(0), ...(caustics?.uniforms ?? {})}});
  topMaterial.name = 'anax-field-top';
  caustics?.register(topMaterial);
  const bottomMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: BOTTOM_FRAGMENT, side: THREE.DoubleSide,
    uniforms: {...shared, map: U(null), u_hasMap: U(0), u_alphaTest: U(0), u_under: U(0), u_row: U(FIELD_SIZE), u_gap: U(null), u_instanced: U(0), u_plantWater: U(0)}});
  bottomMaterial.name = 'anax-field-bottom';
  const overMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: OVER_FRAGMENT, side: THREE.DoubleSide,
    uniforms: {...shared, u_alphaTest: U(0), u_instanced: U(0), u_plantWater: U(0)}, depthTest: false, depthWrite: false, blending: THREE.CustomBlending,
    blendEquation: THREE.MaxEquation, blendEquationAlpha: THREE.AddEquation, blendSrc: THREE.OneFactor, blendDst: THREE.OneFactor, blendSrcAlpha: THREE.OneFactor,
    blendDstAlpha: THREE.OneFactor});
  overMaterial.name = 'anax-field-over';
  const countMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: COUNT_FRAGMENT, side: THREE.DoubleSide,
    uniforms: {...shared, u_alphaTest: U(0), u_top: U(null), u_low: U(null), u_instanced: U(0), u_plantWater: U(0)}, depthTest: false, depthWrite: false,
    blending: THREE.CustomBlending, blendEquation: THREE.AddEquation, blendSrc: THREE.OneFactor, blendDst: THREE.OneFactor, blendSrcAlpha: THREE.OneFactor,
    blendDstAlpha: THREE.OneFactor});
  countMaterial.name = 'anax-field-count';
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
  countMaterial.onBeforeRender = bind(countMaterial);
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

  const makeTarget = (width, height, format, type, depthBuffer = false, count = 1) => new THREE.WebGLRenderTarget(width, height, {type, format,
    minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter, colorSpace: THREE.NoColorSpace, generateMipmaps: false, depthBuffer, count});
  // What a plane keeps, its two squares side by side (the near one in the left half, the far one in the right): the colours, the second solids' north of the
  // first's; the columns; their coarse cells.
  const slot = k => (targets[k] ??= {colours: makeTarget(2 * FIELD_SIZE, 2 * FIELD_SIZE, THREE.RGBAFormat, THREE.UnsignedByteType),
    columns: makeTarget(2 * FIELD_SIZE, FIELD_SIZE, THREE.RGBAFormat, THREE.HalfFloatType), coarse: makeTarget(2 * CELLS, CELLS, THREE.RGBAFormat, THREE.HalfFloatType)});
  // What one square is drawn into, shared by every square of every plane and made at first use: the tops (colour and height; a mark a texel, a byte) and
  // the lows, each with the look from the plane (or the floor) in the lower half and the look from the kept water in the upper; the counts, whose first
  // target the pass over the plane borrows before them; the heights in the water.
  let square = null, overs = 0, seconds = 0;
  const makeSquare = () => {
    const tops = makeTarget(FIELD_SIZE, 2 * FIELD_SIZE, THREE.RGBAFormat, THREE.HalfFloatType, true, 2);
    tops.textures[1].format = THREE.RedFormat;
    tops.textures[1].type = THREE.UnsignedByteType;
    return {tops, lows: makeTarget(FIELD_SIZE, 2 * FIELD_SIZE, THREE.RedFormat, THREE.HalfFloatType, true),
      counts: makeTarget(FIELD_SIZE, FIELD_SIZE, THREE.RGBAFormat, THREE.HalfFloatType, false, 2), gap: makeTarget(FIELD_SIZE, FIELD_SIZE, THREE.RGBAFormat, THREE.HalfFloatType)};
  };
  // The passes over a whole target, made at their first use: one triangle.
  let full = null;
  const fullPass = (name, fragmentShader, uniforms) => {
    const material = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: FULL_VERTEX, fragmentShader, uniforms, depthTest: false, depthWrite: false});
    material.name = name;
    return material;
  };
  function makeFull() {
    const geometry = new THREE.BufferGeometry();
    geometry.setAttribute('position', new THREE.Float32BufferAttribute([-1, -1, 0, 3, -1, 0, -1, 3, 0], 3));
    const gap = fullPass('anax-field-gap', GAP_FRAGMENT, {u_top: U(null), u_mark: U(null), u_low: U(null), u_first: U(null), u_second: U(null)});
    const mesh = new THREE.Mesh(geometry, gap);
    mesh.frustumCulled = false;
    mesh.layers.set(STRUCTURE_LAYER); // drawn with the top camera, which sees that layer alone
    const own = new THREE.Scene();
    own.add(mesh);
    return {scene: own, mesh, geometry, materials: {gap,
      columns: fullPass('anax-field-columns', COLUMNS_FRAGMENT, {u_top: U(null), u_mark: U(null), u_low: U(null), u_gap: U(null), u_floor: shared.u_floor, u_layers: U(1), u_column: U(0)}),
      colour: fullPass('anax-field-colour', COLOUR_FRAGMENT, {u_top: U(null), u_low: U(null), u_gap: U(null), u_columns: U(null), u_layers: U(1), u_column: U(0)}),
      coarse: fullPass('anax-field-coarse', COARSE_FRAGMENT, {u_columns: U(null)})}};
  }
  /** One of those passes over the part of a target from column `x` and row `y`, `n` texels a side (the whole target without `n`). */
  function drawFull(name, target, x = 0, y = 0, n = 0) {
    full.mesh.material = full.materials[name];
    target.viewport.set(x, y, n || target.width, n || target.height);
    renderer.setRenderTarget(target);
    renderer.render(full.scene, topCamera);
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
    target.viewport.set(0, 0, target.width, target.height);
    renderer.setRenderTarget(target);
    renderer.setClearColor(clear.setRGB(value, value, value), value);
    renderer.clear(true, true, true);
  }
  // One square's structures into a target's lower half (`row` 0) or its upper (FIELD_SIZE), from `from` (grid height) along the camera's look `depth` metres.
  function draw(target, camera, material, frame, from, depth, row = 0) {
    const half = frame.n * frame.texel / 2, origin = engine.origin;
    camera.left = -half; camera.right = half; camera.top = half; camera.bottom = -half;
    camera.near = 0; camera.far = depth;
    camera.updateProjectionMatrix();
    const cx = frame.x0 + half - origin.x, cy = frame.y0 + half - origin.y;
    camera.position.set(cx, cy, from);
    camera.updateMatrixWorld(true);
    target.viewport.set(0, row, FIELD_SIZE, FIELD_SIZE);
    target.scissor.set(0, row, FIELD_SIZE, FIELD_SIZE);
    target.scissorTest = true;
    renderer.setRenderTarget(target);
    scene.overrideMaterial = material;
    renderer.render(scene, camera);
    scene.overrideMaterial = null;
    target.scissorTest = false;
  }
  // One square of a plane (`level` 0 the near one, 1 the far one) into the plane's targets. `cut`: a structure crosses the plane (reaching `highest`);
  // `layers`: how many solids a texel may hold.
  function drawSquare(target, level, frame, height, depth, cut, highest, layers) {
    const {tops, lows, counts, gap} = square, pass = full.materials, top = topMaterial.uniforms, bottom = bottomMaterial.uniforms;
    top.u_cut.value = cut ? 1 : 0;
    top.u_under.value = bottom.u_under.value = 0;
    // What stands over the plane, where a structure crosses it: which columns the plane cuts (ADR 0076 amended 2026-12-22).
    if (cut) {
      clearTarget(counts, 0);
      const from = height - FIELD_FLUSH;
      draw(counts, overCamera, overMaterial, frame, from, highest - from + 1);
    }
    top.u_over.value = cut ? counts.textures[0] : null;
    clearTarget(tops, EMPTY_TOP);
    draw(tops, topCamera, topMaterial, frame, height, depth);
    // A texel with a top but nothing seen from below it is open down to the floor.
    clearTarget(lows, 1 + depth);
    draw(lows, bottomCamera, bottomMaterial, frame, height - depth, depth);
    if (layers > 1) {
      // The tallest open water of each column, and what is seen down and up from it.
      countMaterial.uniforms.u_top.value = tops.textures[0];
      countMaterial.uniforms.u_low.value = lows.texture;
      clearTarget(counts, 0);
      draw(counts, topCamera, countMaterial, frame, height, depth);
      const of = pass.gap.uniforms;
      of.u_top.value = tops.textures[0];
      of.u_mark.value = tops.textures[1];
      of.u_low.value = lows.texture;
      of.u_first.value = counts.textures[0];
      of.u_second.value = counts.textures[1];
      drawFull('gap', gap);
      top.u_under.value = bottom.u_under.value = 1;
      top.u_over.value = bottom.u_gap.value = gap.texture;
      draw(tops, topCamera, topMaterial, frame, height, depth, FIELD_SIZE);
      draw(lows, bottomCamera, bottomMaterial, frame, height - depth, depth, FIELD_SIZE);
    }
    const into = pass.columns.uniforms;
    into.u_top.value = tops.textures[0];
    into.u_mark.value = tops.textures[1];
    into.u_low.value = lows.texture;
    into.u_gap.value = gap.texture;
    into.u_layers.value = layers;
    into.u_column.value = level * FIELD_SIZE;
    drawFull('columns', target.columns, level * FIELD_SIZE, 0, FIELD_SIZE);
    const colour = pass.colour.uniforms;
    colour.u_top.value = tops.textures[0];
    colour.u_low.value = lows.texture;
    colour.u_gap.value = gap.texture;
    colour.u_columns.value = target.columns.texture;
    colour.u_layers.value = layers;
    colour.u_column.value = level * FIELD_SIZE;
    for (let layer = 0; layer < layers; layer++) drawFull('colour', target.colours, level * FIELD_SIZE, layer * FIELD_SIZE, FIELD_SIZE);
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
      const {mesh, materials} = full ??= makeFull();
      return [{key: 'field-top', material: topMaterial, mesh, defines: code ? {CAUSTICS: code} : {}},
        ...Object.entries({bottom: bottomMaterial, over: overMaterial, count: countMaterial, ...materials}).map(([name, material]) => ({key: `field-${name}`, material, mesh, defines: {}}))];
    },
    /** The planes drawn this frame: [{height, levels: [{x0, y0, texel, n}] (near first), box}] (grid metres). */
    get fields() { return [...drawn.values()].map(f => ({height: f.height, levels: f.levels.map(l => ({...l})), box: {...f.box}})); },
    get count() { return drawn.size; },
    get targets() { return targets.length; },
    /** The planes for which what stands over the plane was drawn last frame (those a structure crosses). */
    get overs() { return overs; },
    /** The planes whose field held a second solid under the first last frame. */
    get seconds() { return seconds; },
    /** `pixel`: the metres a pixel spans per metre of distance (2 tan(fov / 2) / the drawing buffer's height); `layers`: the solids a texel may hold, 2 or 1. */
    frame(planes, eye, corners, pixel, layers = 2) {
      const next = new Map(), all = structures.size ? boxes() : [];
      const chosen = [...planes].sort((a, b) => a.distance - b.distance || a.key - b.key);
      const nextTexels = new Map(), nextNear = new Map();
      const forward = corners.reduce((sum, d) => [sum[0] + d[0], sum[1] + d[1]], [0, 0]);
      let k = 0;
      overs = seconds = 0;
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
        square ??= makeSquare();
        full ??= makeFull();
        shared.u_plane.value = plane.height;
        shared.u_floor.value = depth;
        const cut = crossesPlane(all, levels, plane.height), highest = all.reduce((most, b) => Math.max(most, b.z1), plane.height);
        if (cut) overs++;
        if (layers > 1) seconds++;
        levels.forEach((frame, level) => drawSquare(target, level, frame, plane.height, depth, cut, highest, layers));
        full.materials.coarse.uniforms.u_columns.value = target.columns.texture;
        drawFull('coarse', target.coarse);
        next.set(planeKey(plane.height), {height: plane.height, depth, levels, box, layers, colours: target.colours.texture, columns: target.columns.texture, coarse: target.coarse.texture});
      }
      if (k) renderer.setRenderTarget(null);
      drawn = next;
      texels = nextTexels;
      nearTexels = nextNear;
    },
    sourceFor(height) { return drawn.get(planeKey(height)) ?? null; },
    /**
     * The field drawn last frame for the plane at `height`, read back for checks (slow: two whole-target reads): {height, floor, levels, box, layers, top(level, i,
     * j, layer), bottom(level, i, j, layer), colour(level, i, j, layer), doubted(level, i, j, layer)} in view3d-water.js's traceField form (grid heights; the top -Infinity where nothing
     * stands), or null. Its coarse cells are worked out from its texels as the coarse pass does.
     */
    read(height) {
      const f = drawn.get(planeKey(height));
      if (!f) return null;
      const k = [...drawn.keys()].indexOf(planeKey(height)), t = targets[k], n = FIELD_SIZE;
      const colours = new Uint8Array(4 * n * n * 4), columns = new Float32Array(2 * n * n * 4), gl = renderer.getContext(), previous = renderer.getRenderTarget();
      renderer.readRenderTargetPixels(t.colours, 0, 0, 2 * n, 2 * n, colours);
      renderer.setRenderTarget(t.columns);
      gl.readPixels(0, 0, 2 * n, n, gl.RGBA, gl.FLOAT, columns);
      renderer.setRenderTarget(previous);
      const at = (level, i, j) => 4 * (j * 2 * n + i + level * n);
      return {height: f.height, floor: f.height - f.depth, levels: f.levels.map(l => ({...l})), box: {...f.box}, layers: f.layers,
        top: (level, i, j, layer = 0) => { const v = columns[at(level, i, j) + 2 * layer]; return v <= EMPTY_TOP / 2 ? -Infinity : f.height + v; },
        bottom: (level, i, j, layer = 0) => { const v = columns[at(level, i, j) + 2 * layer + 1]; return v >= EMPTY_BOTTOM / 2 ? Infinity : f.height + v; },
        colour: (level, i, j, layer = 0) => [0, 1, 2].map(c => colours[at(level, i, j + layer * n) + c] / 255),
        doubted: (level, i, j, layer = 0) => { const v = colours[at(level, i, j + layer * n) + 3]; return v === 255 ? null : v / 254; }};
    },
    release() {
      for (const t of targets) { t.colours.dispose(); t.columns.dispose(); t.coarse.dispose(); }
      targets.length = 0;
      if (square) for (const t of Object.values(square)) t.dispose();
      square = null;
      for (const u of [topMaterial.uniforms.u_over, bottomMaterial.uniforms.u_gap, countMaterial.uniforms.u_top, countMaterial.uniforms.u_low]) u.value = null;
      drawn = new Map();
    },
    dispose() { this.release(); caustics?.unregister(topMaterial); topMaterial.dispose(); bottomMaterial.dispose(); overMaterial.dispose(); countMaterial.dispose();
      if (full) { for (const material of Object.values(full.materials)) material.dispose(); full.geometry.dispose(); } full = null; },
  };
}
