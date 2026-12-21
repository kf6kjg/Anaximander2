// The Linden plants' baked light on the 3D page (ADR 0082). A plant content's glb carries, in its `ANAX_plant_light` extension, each
// placed plant's light: a tree's grid of side³ samples over its species model's box (level 0's, in the model's glTF frame), packed with the other
// trees' grids of the content into one RGBA 3D texture, and a grass blade's one sample. Each sample holds the local light (point lights and
// projectors, as a share of the look's reference colour: localRange · byte²) in RGB and the sun's (or moon's) visibility in A. Each mesh carries the
// sky-only vertex light as `_AMBIENT` beside its full-sun vertex colour, so a texel's light is
//
//   mix(ambient, full, visibility) + local
//
// read trilinearly at the fragment's model-frame position (the vertex position before the instance's matrix, so the grid turns and scales with the
// plant). A content without the extension (one from before ADR 0082) draws as ADR 0080 drew it: full sun, no local light.
//
// A node with a plant under the water (ADR 0087) also carries the instance attribute `_WATER` (normalised bytes, white
// above the water): the hue and depth the water takes from the sun's and the sky's light at the plant's middle, so its light is
//
//   mix(ambient, full, visibility) · water + local
//
// A node without `_WATER` draws as before.
//
// The logic (`gridCoordinate`, `decodeLocal`, `plantShade`, `patchShader`, `plantLightInfo`) is engine-free for Node tests; `plantLightPlugin` and
// `applyPlantLight` touch three.js objects only through the ones they are handed.

export const PLANT_LIGHT_EXTENSION = 'ANAX_plant_light';
/** The geometry attributes three's loader gives the light: instance attributes keep their glTF names, a mesh's own are lower-cased. */
export const GRID_ATTRIBUTE = '_LIGHTGRID', SAMPLE_ATTRIBUTE = '_LIGHT', AMBIENT_ATTRIBUTE = '_ambient';
/** A submerged plant's tint (ADR 0087): an instance attribute, so it keeps its glTF name. */
export const WATER_ATTRIBUTE = '_WATER';
/** The shader modes: none (no light baked), a tree's grid, a blade's one sample. */
export const MODE_NONE = 0, MODE_GRID = 1, MODE_INSTANCE = 2;

/**
 * The 3D texture coordinate (0..1 each) of model-frame point `local` [x, y, z] of the tree in grid slot `slot`: `box` [min x, y, z, max x, y, z] the
 * grid's extent, `layout` {columns, rows, side}. Each coordinate stays at least half a texel inside the slot, so filtering never reads a neighbour's.
 */
export function gridCoordinate(local, box, slot, layout) {
  const {columns, rows, side} = layout;
  const cell = [0, 1, 2].map(k => {
    const size = Math.max(box[k + 3] - box[k], 1e-4);
    return Math.min(Math.max((local[k] - box[k]) / size * side, 0.5), side - 0.5);
  });
  const row = Math.floor((slot + 0.5) / columns), column = slot - row * columns;
  return [(column * side + cell[0]) / (columns * side), (row * side + cell[1]) / (rows * side), cell[2] / side];
}

/** The local share a normalised byte (0..1) holds. */
export const decodeLocal = (value, range) => range * value * value;

/**
 * A texel's light: `full` and `ambient` the vertex lights [r, g, b], `sample` [r, g, b, a] the normalised light bytes, `range` the local range, `water`
 * the instance's normalised water tint [r, g, b] (white, the default, above the water).
 */
export function plantShade(full, ambient, sample, range, water = [1, 1, 1]) {
  return [0, 1, 2].map(c => (ambient[c] + (full[c] - ambient[c]) * sample[3]) * water[c] + decodeLocal(sample[c], range));
}

/**
 * The page's switch for the baked light, shared by every lit plant material and the structure fields: `anaxPlantLightOn` 1 (the default) applies it,
 * 0 draws the plants as a client without the extension does (full sun, no local light): `/3d?plantLight=off` or `anax3d.setPlantLight(false)`.
 */
export const plantLightUniforms = {anaxPlantLightOn: {value: 1}};

/** The GLSL both the plants' materials and the structure fields (view3d-field.js) read the light with. */
export const PLANT_LIGHT_GLSL = `
uniform float anaxPlantLightOn;
uniform highp sampler3D anaxLightGrid;
uniform vec3 anaxBoxMin;
uniform vec3 anaxBoxSize;
uniform vec3 anaxGridLayout;
uniform float anaxLocalRange;
vec4 anaxGridSample(vec3 local, float slot) {
  float side = anaxGridLayout.z;
  vec3 cell = clamp((local - anaxBoxMin) / max(anaxBoxSize, vec3(1e-4)) * side, 0.5, side - 0.5);
  float row = floor((slot + 0.5) / anaxGridLayout.x);
  float column = slot - row * anaxGridLayout.x;
  vec3 texel = vec3(column * side + cell.x, row * side + cell.y, cell.z);
  return texture(anaxLightGrid, texel / vec3(anaxGridLayout.x * side, anaxGridLayout.y * side, side));
}
vec3 anaxPlantLight(vec3 full, vec3 ambient, vec4 light) {
  if (anaxPlantLightOn < 0.5) return full;
  return mix(ambient, full, light.a) + anaxLocalRange * light.rgb * light.rgb;
}
vec3 anaxPlantLight(vec3 full, vec3 ambient, vec4 light, vec3 water) {
  if (anaxPlantLightOn < 0.5) return full;
  return mix(ambient, full, light.a) * water + anaxLocalRange * light.rgb * light.rgb;
}
// A submerged plant's sun share (ADR 0087): the share of its light's luminance the sun's term adds, 1 - Y(sky and local light only) / Y(all),
// the light split the bake already holds (no new bytes). The caustic gain of view3d-structure-caustics.js scales it.
float anaxSunShareOf(vec3 full, vec3 ambient, vec4 light, vec3 water) {
  vec3 withSun = anaxPlantLight(full, ambient, light, water), withoutSun = anaxPlantLight(ambient, ambient, light, water);
  float y = dot(withSun, vec3(0.2126, 0.7152, 0.0722));
  return y > 0.0 ? clamp(1.0 - dot(withoutSun, vec3(0.2126, 0.7152, 0.0722)) / y, 0.0, 1.0) : 0.0;
}
`;

/**
 * A three.js material's shader {vertexShader, fragmentShader} with the plant light patched in (`mode` MODE_GRID or MODE_INSTANCE): the vertex shader
 * passes the model-frame position, the sky-only light and the instance's slot or sample (and with `water` its water tint); the fragment shader replaces
 * the vertex colour's product with the baked light's. A material whose shader lacks the chunks it patches is left as it is (and the function says so by
 * returning false).
 */
export function patchShader(shader, mode, water = false) {
  const vertex = shader.vertexShader, fragment = shader.fragmentShader;
  if (!vertex.includes('#include <begin_vertex>') || !vertex.includes('#include <common>') || !fragment.includes('#include <color_fragment>')
    || !fragment.includes('#include <common>')) return false;
  const grid = mode === MODE_GRID;
  shader.vertexShader = vertex
    .replace('#include <common>', `#include <common>
attribute vec4 ${AMBIENT_ATTRIBUTE};
${grid ? `attribute float ${GRID_ATTRIBUTE};` : `attribute vec4 ${SAMPLE_ATTRIBUTE};`}
varying vec3 vAnaxAmbient;
${grid ? 'varying vec3 vAnaxLocal;\nvarying float vAnaxSlot;' : 'varying vec4 vAnaxLight;'}${water ? `
attribute vec4 ${WATER_ATTRIBUTE};
varying vec3 vAnaxWater;` : ''}`)
    .replace('#include <begin_vertex>', `#include <begin_vertex>
vAnaxAmbient = ${AMBIENT_ATTRIBUTE}.rgb;
${grid ? `vAnaxLocal = position;\nvAnaxSlot = ${GRID_ATTRIBUTE};` : `vAnaxLight = ${SAMPLE_ATTRIBUTE};`}${water ? `
vAnaxWater = ${WATER_ATTRIBUTE}.rgb;` : ''}`);
  shader.fragmentShader = fragment
    .replace('#include <common>', `#include <common>
${PLANT_LIGHT_GLSL}
varying vec3 vAnaxAmbient;
${grid ? 'varying vec3 vAnaxLocal;\nvarying float vAnaxSlot;' : 'varying vec4 vAnaxLight;'}${water ? '\nvarying vec3 vAnaxWater;' : ''}`)
    .replace('#include <color_fragment>', water ? `float anaxSunShare = 0.0;
#if defined( USE_COLOR ) || defined( USE_COLOR_ALPHA )
  vec4 anaxSample = ${grid ? 'anaxGridSample(vAnaxLocal, vAnaxSlot)' : 'vAnaxLight'};
  diffuseColor.rgb *= anaxPlantLight(vColor.rgb, vAnaxAmbient, anaxSample, vAnaxWater);
#ifdef CAUSTICS
  anaxSunShare = anaxSunShareOf(vColor.rgb, vAnaxAmbient, anaxSample, vAnaxWater);
#endif
#endif` : `#if defined( USE_COLOR ) || defined( USE_COLOR_ALPHA )
  diffuseColor.rgb *= anaxPlantLight(vColor.rgb, vAnaxAmbient, ${grid ? 'anaxGridSample(vAnaxLocal, vAnaxSlot)' : 'vAnaxLight'});
#endif`);
  return true;
}

/**
 * The light a plant content's glTF json gives node `index`: {mode, box, layout, range} (layout {columns, rows, side, bufferView} for a grid), or
 * null where the node has none or the content's extension does not hold together (a client then draws the node unlit by it, as before ADR 0082).
 */
export function plantLightInfo(json, index) {
  const root = json?.extensions?.[PLANT_LIGHT_EXTENSION], node = json?.nodes?.[index]?.extensions?.[PLANT_LIGHT_EXTENSION];
  if (!root || !node || !Array.isArray(node.box) || node.box.length !== 6) return null;
  const range = Number(root.localRange);
  if (!(range > 0)) return null;
  if (node.mode === 'instance') return {mode: MODE_INSTANCE, box: node.box, layout: null, range};
  const grid = root.grid;
  if (node.mode !== 'grid' || !grid || !(grid.side >= 1) || !(grid.columns >= 1) || !(grid.rows >= 1)) return null;
  return {mode: MODE_GRID, box: node.box, layout: {columns: grid.columns, rows: grid.rows, side: grid.side, bufferView: grid.bufferView}, range};
}

/**
 * Gives one plant mesh its light: each material is cloned (the content's materials are shared by species of one picture, and the box is the
 * species'), patched at compile and given the uniforms; `material.userData.anaxPlantLight` holds them for the structure fields ({mode, water,
 * uniforms}: `water` when the mesh has the submerged plants' tint). The grid texture is named on the material (`anaxLightGrid`) so the tile renderer,
 * which disposes the textures it finds on a tile's materials, disposes it with the tile.
 */
export function applyPlantLight(THREE, mesh, info, texture) {
  if (!mesh.geometry.getAttribute(AMBIENT_ATTRIBUTE) || !mesh.geometry.getAttribute(info.mode === MODE_GRID ? GRID_ATTRIBUTE : SAMPLE_ATTRIBUTE)) return false;
  if (info.mode === MODE_GRID && !texture) return false;
  const water = Boolean(mesh.geometry.getAttribute(WATER_ATTRIBUTE));
  const one = source => {
    const material = source.clone();
    const b = info.box, layout = info.layout ?? {columns: 1, rows: 1, side: 1};
    const uniforms = {anaxLightGrid: {value: texture ?? null}, anaxBoxMin: {value: new THREE.Vector3(b[0], b[1], b[2])},
      anaxBoxSize: {value: new THREE.Vector3(b[3] - b[0], b[4] - b[1], b[5] - b[2])},
      anaxGridLayout: {value: new THREE.Vector3(layout.columns, layout.rows, layout.side)}, anaxLocalRange: {value: info.range},
      anaxPlantLightOn: plantLightUniforms.anaxPlantLightOn};
    material.userData = {...material.userData, anaxPlantLight: {mode: info.mode, water, uniforms}};
    if (texture) material.anaxLightGrid = texture;
    material.onBeforeCompile = shader => { if (patchShader(shader, info.mode, water)) Object.assign(shader.uniforms, uniforms); };
    material.customProgramCacheKey = () => `anax-plant-light-${info.mode}${water ? '-water' : ''}`;
    return material;
  };
  mesh.material = Array.isArray(mesh.material) ? mesh.material.map(one) : one(mesh.material);
  return true;
}

/**
 * A species picture's mip chain that keeps its coverage at the cutoff. The leaves are cut boolean at `cutoff` (ADR 0082 amended), and
 * a plain box-filtered chain loses them with distance: a leaf picture is sparse (12 to 48% of its leaf quadrant on the development grid), so its 2 x 2
 * means fall under the cutoff and the crowns thin out from level 5 (8 texels a quadrant) and vanish by level 6. Each level here is the 2 x 2 mean of the
 * one above (alpha-weighted colour), and its alpha is scaled by the factor that brings its share of texels at or over the cutoff closest to level 0's
 * (Castaño's coverage-preserving mipmaps); texels with no alpha take the level's mean colour, so no dark fringe filters in. `rgba` the level 0 bytes
 * (rows top first), `width` and `height` its size. Returns the levels below 0, down to 1 x 1: [{width, height, data (Uint8ClampedArray)}].
 */
export function coverageMips(rgba, width, height, cutoff) {
  let w = width, h = height;
  let alpha = new Float32Array(w * h), colour = new Float32Array(w * h * 3);
  for (let i = 0; i < w * h; i++) {
    const a = rgba[4 * i + 3] / 255;
    alpha[i] = a;
    for (let c = 0; c < 3; c++) colour[3 * i + c] = rgba[4 * i + c] / 255 * a;
  }
  const coverage = (values, scale) => { let n = 0; for (const a of values) if (a * scale >= cutoff) n++; return n / values.length; };
  const target = coverage(alpha, 1);
  const levels = [];
  while (w > 1 || h > 1) {
    const nw = Math.max(1, w >> 1), nh = Math.max(1, h >> 1);
    const na = new Float32Array(nw * nh), nc = new Float32Array(nw * nh * 3);
    for (let y = 0; y < nh; y++) for (let x = 0; x < nw; x++) {
      const o = y * nw + x;
      for (const [dx, dy] of [[0, 0], [1, 0], [0, 1], [1, 1]]) {
        const sx = Math.min(w - 1, 2 * x + dx), sy = Math.min(h - 1, 2 * y + dy), s = sy * w + sx;
        na[o] += alpha[s] / 4;
        for (let c = 0; c < 3; c++) nc[3 * o + c] += colour[3 * s + c] / 4;
      }
    }
    w = nw; h = nh; alpha = na; colour = nc;
    // The smallest scale whose coverage reaches level 0's (coverage only grows with the scale), or the one just under it if that is closer; then,
    // of the scales that give that same coverage, the one nearest 1, so a level that needs no scaling (a solid picture) keeps its alpha.
    let lo = 0, hi = 256;
    for (let k = 0; k < 30; k++) { const mid = (lo + hi) / 2; if (coverage(alpha, mid) >= target) hi = mid; else lo = mid; }
    const best = Math.abs(coverage(alpha, lo) - target) < Math.abs(coverage(alpha, hi) - target) ? lo : hi, reached = coverage(alpha, best);
    let top = best, over = 256;
    for (let k = 0; k < 30; k++) { const mid = (top + over) / 2; if (coverage(alpha, mid) <= reached) top = mid; else over = mid; }
    const scale = Math.min(Math.max(1, best), top);
    let mean = [0, 0, 0], weight = 0;
    for (let i = 0; i < w * h; i++) { weight += alpha[i]; for (let c = 0; c < 3; c++) mean[c] += colour[3 * i + c]; }
    mean = mean.map(v => weight > 0 ? v / weight : 0);
    const data = new Uint8ClampedArray(w * h * 4);
    for (let i = 0; i < w * h; i++) {
      const a = alpha[i];
      for (let c = 0; c < 3; c++) data[4 * i + c] = Math.round(255 * (a > 0 ? colour[3 * i + c] / a : mean[c]));
      data[4 * i + 3] = Math.round(255 * Math.min(1, a * scale));
    }
    levels.push({width: w, height: h, data});
  }
  return levels;
}

/**
 * Gives a plant material's picture the coverage-preserving mip chain (`coverageMips`): level 0 stays the decoded image, the levels below are built
 * from its pixels (read back through a 2D canvas) and the texture's own generation is turned off. Done once per texture; a texture whose pixels
 * cannot be read keeps three.js's chain. Returns whether it was given the chain.
 */
export function preserveCoverage(texture, cutoff) {
  if (!texture?.image || texture.userData?.anaxCoverageMips !== undefined) return Boolean(texture?.userData?.anaxCoverageMips);
  texture.userData = {...texture.userData, anaxCoverageMips: false};
  const image = texture.image, width = image.width, height = image.height;
  if (!(width > 0 && height > 0) || typeof OffscreenCanvas === 'undefined') return false;
  const context = new OffscreenCanvas(width, height).getContext('2d', {willReadFrequently: true});
  if (!context) return false;
  context.drawImage(image, 0, 0);
  const pixels = context.getImageData(0, 0, width, height).data;
  texture.mipmaps = [image, ...coverageMips(pixels, width, height, cutoff).map(level => new ImageData(level.data, level.width, level.height))];
  texture.generateMipmaps = false;
  texture.needsUpdate = true;
  texture.userData.anaxCoverageMips = true;
  return true;
}

/**
 * The glTF loader plugin (GLTFExtensionsPlugin's `plugins`) that lights the plant contents: after the root is parsed it reads the grids' buffer view
 * into one 3D texture (RGBA bytes, linear filtering, clamped) and gives each lit node's instanced meshes their light. `counts` (optional) gathers
 * {contents, meshes, grids, bytes} for the page's statistics.
 */
export function plantLightPlugin(THREE, counts = null) {
  return parser => ({
    name: 'ANAX_PLANT_LIGHT_LOADER',
    async afterRoot(result) {
      const json = parser.json;
      if (!json?.extensions?.[PLANT_LIGHT_EXTENSION]) return;
      const grid = json.extensions[PLANT_LIGHT_EXTENSION].grid;
      let texture = null;
      if (grid && Number.isInteger(grid.bufferView)) {
        const buffer = await parser.getDependency('bufferView', grid.bufferView);
        const width = grid.columns * grid.side, height = grid.rows * grid.side, depth = grid.side;
        if (buffer.byteLength === width * height * depth * 4) {
          texture = new THREE.Data3DTexture(new Uint8Array(buffer), width, height, depth);
          texture.format = THREE.RGBAFormat;
          texture.type = THREE.UnsignedByteType;
          texture.minFilter = texture.magFilter = THREE.LinearFilter;
          texture.wrapS = texture.wrapT = texture.wrapR = THREE.ClampToEdgeWrapping;
          texture.colorSpace = THREE.NoColorSpace;
          texture.generateMipmaps = false;
          texture.unpackAlignment = 1;
          texture.name = 'anax-plant-light';
          texture.needsUpdate = true;
          if (counts) { counts.grids += grid.count ?? 0; counts.bytes += buffer.byteLength; }
        }
      }
      let lit = 0;
      for (const [object, association] of parser.associations) {
        if (!object?.isObject3D || !Number.isInteger(association?.nodes)) continue;
        const info = plantLightInfo(json, association.nodes);
        if (!info) continue;
        object.traverse(mesh => { if (mesh.isInstancedMesh && applyPlantLight(THREE, mesh, info, texture)) lit++; });
      }
      // A texture no material names would never be disposed by the tile renderer: drop it here.
      if (texture && lit === 0) texture.dispose();
      if (counts) { counts.contents++; counts.meshes += lit; }
    },
  });
}
