// Caustics on structures and plants (ADR 0087). A structure or plant fragment under its region's water takes the bed's gain
// `1 + f (k' - 1)` (view3d-water.js `causticFactor`): `f` the fragment's sun share (the structure's baked page, or a plant's light split), `k` the
// gain read where the fragment's refracted sun ray meets the flat surface (`x_s = p + l_r (h - p_z) / l_{r,z}`, depth `h - p_z`: the water shader's own
// `w_causticGain`, moved to view3d-water-glsl.js and used here unchanged: one caustic model), `k' = 1 + (k - 1) 0.98^(kd L_s)` its fade. There is no
// n . l_r weight: `f` already carries it, so a shaded side (`f` 0) takes none, and a sun-facing side takes the caustic as a top does.
//
// The gain is applied in linear light through the fragment's own look's display step (`w_displayed`, as the bed's is). It is applied
// - to the structure and plant materials the opaque pass draws (this module patches their shaders, as view3d-plants.js patches the plants' light), so
//   a side seen through the water, whose colour the water takes from the opaque pass (`sideSeen`, ADR 0076), has it, and so does everything seen with
//   refraction off or through a pane;
// - in the structure fields' top pass (view3d-field.js, which draws the tops the bent ray hits with its own override material) by the same chunk.
// The water shader is not touched: no sampler is added to it. The program of a structure material gains the region, cell,
// look and water tables, the caustic array and its sun page (6 samplers, below the 16 WebGL2 guarantees), only while a caustic tier is drawn
// (`CAUSTICS` defined); with the tier off the shader is as it was, and a dry content's material is never patched at all.
//
// The logic that needs no engine (`sunTextureOf`, `patchStructureShader`, `STRUCTURE_CAUSTIC_GLSL`) is for Node tests; `createStructureCaustics` touches
// three.js objects only through the ones it is handed.
import {CAUSTIC_CODES, CAUSTIC_BRACKETS} from './view3d-caustics.js';
import {CAUSTIC_GAIN_GLSL, DISPLAY_GLSL, LOOK_GLSL} from './view3d-water-glsl.js';
import {IOR} from './view3d-water.js';

/** The uniforms the water pass shares with these materials (the same objects, so one write serves both): `u_structureOffset` is the engine's world to the
 * camera region's local frame (the water pass sets it each frame). */
export const SHARED_UNIFORMS = ['u_normal', 'u_causticCode', 'u_causticFocal', 'u_causticSpread', 'u_causticWash', 'u_causticBlend', 'u_causticTrace',
  'u_phase', 'u_layer0', 'u_layer1', 'u_layer2', 'u_lookTex', 'u_waterTex', 'u_regionTex', 'u_cellTex', 'u_camRegion', 'u_window', 'u_void', 'u_voidCol',
  'u_structureOffset'];

const f = value => Number.isInteger(value) ? `${value}.0` : String(value);

/**
 * The GLSL both the patched structure materials and the field's top pass call: `anaxCaustic(shown, world, share, foot)` takes a fragment's displayed colour
 * `shown`, its position in the engine's world, its sun share and its footprint (m) and returns the colour with the caustic gain applied; unchanged
 * where the share is 0 or the point is not under its region's water. Everything is inside `#ifdef CAUSTICS`: with no tier drawn it is empty.
 */
export const STRUCTURE_CAUSTIC_GLSL = `
#ifdef CAUSTICS
precision highp sampler2D;
precision highp sampler2DArray;
uniform sampler2DArray u_normal;
uniform vec3 u_causticCode;
uniform vec3 u_causticFocal;
uniform vec3 u_causticSpread;
uniform vec3 u_causticWash;
uniform vec3 u_causticBlend[${3 * CAUSTIC_BRACKETS}];
uniform vec2 u_causticTrace;
uniform vec2 u_phase;
uniform vec2 u_layer0;
uniform vec2 u_layer1;
uniform vec2 u_layer2;
uniform sampler2D u_lookTex;
uniform sampler2D u_waterTex;
uniform sampler2D u_regionTex;
uniform sampler2D u_cellTex;
uniform vec2 u_camRegion;
uniform vec2 u_window;
uniform float u_void;
uniform vec3 u_voidCol;
uniform vec3 u_structureOffset;
const float NODEPTH = 1.0e30;
const float IOR = ${f(IOR)};
${LOOK_GLSL}${CAUSTIC_GAIN_GLSL}${DISPLAY_GLSL}
// The displayed colour shown of a fragment at world (the engine's world: the grid less its origin), its sun share and its footprint, with the caustic
// gain of the water over it (ADR 0087): 1 + f (k' - 1), k' the gain faded by the sun's path in the water through its look's kd.
vec3 anaxCaustic(vec3 shown, vec3 world, float share, float foot) {
  if (!(share > 0.0)) return shown;
  vec3 p = world + u_structureOffset;
  float depth = waterOf(columnAt(floor(p.xy / 256.0))) - p.z;
  if (!(depth > 0.0)) return shown;
  int look = w_lookAt(p);
  float sunPath;
  float k = w_causticGain(p.xy, depth, w_water(look, 1).xyz, vec2(w_water(look, 2).a, w_water(look, 3).a), foot, sunPath);
  float fade = pow(0.98, max(w_water(look, 0).a, 0.0) * sunPath);
  float gain = 1.0 + (1.0 + (k - 1.0) * fade - 1.0) * clamp(share, 0.0, 1.0);
  return vec3(w_displayed(look, gain, shown.r, 0.0), w_displayed(look, gain, shown.g, 0.0), w_displayed(look, gain, shown.b, 0.0));
}
#endif
`;

/** The sun page (ADR 0087) a structure mesh's primitive names in its `EXT_structural_metadata` property texture, or null. */
export function sunTextureOf(mesh) {
  const metadata = mesh.userData?.structuralMetadata;
  if (!metadata?.textures) return null;
  for (const accessor of metadata.textureAccessors ?? []) {
    const index = accessor.definition?.properties?.sun?.index;
    if (Number.isInteger(index) && metadata.textures[index]) return metadata.textures[index];
  }
  return null;
}

/**
 * Set a structure's sun page up for its upload: linear and mipmapped, as the picture it belongs to is (the file has it unmipmapped: the extension allows
 * nothing else), and one byte a texel, since it is a grey picture of which only red is read: a quarter of the memory of the four the loader would give it.
 * Called as the model is parsed, before the renderer counts the tile's bytes, and again (harmlessly) where the page takes the page up.
 */
export function prepareSunPage(THREE, sun) {
  sun.colorSpace = THREE.NoColorSpace;
  sun.format = THREE.RedFormat;
  sun.generateMipmaps = true;
  sun.minFilter = THREE.LinearMipmapLinearFilter;
  sun.needsUpdate = true;
}

/**
 * A three.js built-in material's shader {vertexShader, fragmentShader} with the caustic gain patched in at the end of the fragment: the vertex shader
 * passes the world position, the fragment calls `anaxCaustic` on `gl_FragColor.rgb` with the share `share` (a GLSL float expression: `sun` reads the
 * material's sun page at its picture's coordinate, `plant` the share the plant light patch computed). Returns false, leaving the shader as it is,
 * where it lacks the chunks it patches.
 */
export function patchStructureShader(shader, source) {
  const vertex = shader.vertexShader, fragment = shader.fragmentShader;
  if (!vertex.includes('#include <begin_vertex>') || !vertex.includes('#include <common>') || !fragment.includes('#include <opaque_fragment>')
    || !fragment.includes('#include <common>')) return false;
  const share = source === 'plant' ? 'anaxSunShare' : 'anaxSunPage';
  shader.vertexShader = vertex
    .replace('#include <common>', `#include <common>
varying vec3 vAnaxWorld;`)
    .replace('#include <begin_vertex>', `#include <begin_vertex>
{
  vec4 anaxLocal = vec4(transformed, 1.0);
#ifdef USE_INSTANCING
  anaxLocal = instanceMatrix * anaxLocal;
#endif
  vAnaxWorld = (modelMatrix * anaxLocal).xyz;
}`);
  shader.fragmentShader = fragment
    .replace('#include <common>', `#include <common>
${STRUCTURE_CAUSTIC_GLSL}
varying vec3 vAnaxWorld;
${source === 'plant' ? '' : 'uniform sampler2D anaxSunMap;'}`)
    .replace('#include <opaque_fragment>', `#include <opaque_fragment>
#ifdef CAUSTICS
{
${source === 'plant' ? '' : `#ifdef USE_MAP
  float anaxSunPage = texture(anaxSunMap, vMapUv).r;
#else
  float anaxSunPage = 0.0;
#endif
`}  float anaxFoot = max(length(dFdx(vAnaxWorld)), length(dFdy(vAnaxWorld)));
  gl_FragColor.rgb = anaxCaustic(gl_FragColor.rgb, vAnaxWorld, ${share}, anaxFoot);
}
#endif`);
  return true;
}

/**
 * The controller. `water` is the water pass (view3d-water-pass.js): its uniforms are shared, and its caustic tier (`caustics.tier`, and `onCaustics` for a
 * change) sets the `CAUSTICS` define of every patched material. `adopt(root)` and `release(root)` follow the tiles' models: a structure mesh with a sun
 * page, and a plant mesh with the submerged plants' tint (`_WATER`), is patched; no other mesh is touched, so a dry content draws as it did. `dress(root)` patches
 * a model that is not shown yet, so that its programs can be made before it is (ADR 0095).
 * `fieldUniforms` are what the structure fields' top pass reads (the shared tables), `register(material)` gives a RawShaderMaterial of that pass the
 * define, `sunOf(material)` a mesh material's sun page.
 */
export function createStructureCaustics({THREE, water}) {
  const shared = {};
  for (const name of SHARED_UNIFORMS) shared[name] = water.uniforms[name];
  const materials = new Set(), registered = new Set();
  let code = 0;
  const defines = material => {
    const next = {...(material.defines ?? {})};
    if (code) next.CAUSTICS = code; else delete next.CAUSTICS;
    material.defines = next;
    material.needsUpdate = true;
  };
  water.onCaustics(tier => {
    code = CAUSTIC_CODES[tier] ?? 0;
    for (const material of materials) defines(material);
    for (const material of registered) defines(material);
  });
  const tier = water.caustics.tier;
  code = CAUSTIC_CODES[tier] ?? 0;
  const counts = {structures: 0, plants: 0};

  function patch(material, source, sun) {
    if (material.userData?.anaxCaustic) return false;
    const uniforms = {...shared};
    if (source === 'sun') uniforms.anaxSunMap = {value: sun};
    const previous = material.onBeforeCompile?.bind(material);
    material.onBeforeCompile = (shader, renderer) => {
      previous?.(shader, renderer);
      if (patchStructureShader(shader, source)) Object.assign(shader.uniforms, uniforms);
    };
    const key = material.customProgramCacheKey?.bind(material);
    material.customProgramCacheKey = () => `${key ? key() : ''}|anax-caustic-${source}`;
    material.userData = {...material.userData, anaxCaustic: {source, sun}};
    // The tile renderer disposes the textures it finds on a tile's materials; the sun page is named on the material so that it goes with the tile.
    if (sun) material.anaxSunMap = sun;
    defines(material);
    return true;
  }
  /** Every material of a model that takes the gain, patched: `visit(material, source)` for each. */
  function dress(root, visit = () => {}) {
    root.traverse(mesh => {
      if (!mesh.isMesh || !mesh.userData.anaxStructure) return;
      const list = Array.isArray(mesh.material) ? mesh.material : [mesh.material];
      if (mesh.userData.anaxPlant) {
        // Only the nodes with submerged plants carry the tint (ADR 0082 amended); the plant patch computes their light split.
        for (const material of list) if (material.userData?.anaxPlantLight?.water) { patch(material, 'plant', null); visit(material, 'plant'); }
        return;
      }
      const sun = sunTextureOf(mesh);
      if (!sun) return;
      for (const material of list) {
        if (!material.map) continue;
        if (!material.userData?.anaxCaustic) { prepareSunPage(THREE, sun); patch(material, 'sun', sun); }
        visit(material, 'sun');
      }
    });
  }

  return {
    uniforms: shared,
    /** The sun page of the material of a mesh, or null. */
    sunOf: material => material?.userData?.anaxCaustic?.sun ?? null,
    /** Give a field pass's material the define (and keep it in step with the tier). */
    register(material) { registered.add(material); defines(material); },
    unregister(material) { registered.delete(material); },
    /** The defines a material is drawn with at a tier's code (CAUSTIC_CODES; 0 for none): its own where it takes no gain. */
    definesAt(material, at) {
      if (!material.userData?.anaxCaustic) return material.defines;
      const {CAUSTICS, ...rest} = material.defines ?? {};
      return at ? {...rest, CAUSTICS: at} : rest;
    },
    dress: root => dress(root),
    adopt(root) {
      dress(root, (material, source) => {
        if (materials.has(material)) return;
        materials.add(material);
        counts[source === 'plant' ? 'plants' : 'structures']++;
        if ((material.defines?.CAUSTICS ?? 0) !== code) defines(material); // the tier changed since it was dressed
      });
    },
    release(root) {
      root?.traverse(mesh => {
        if (!mesh.isMesh) return;
        for (const material of Array.isArray(mesh.material) ? mesh.material : [mesh.material]) materials.delete(material);
      });
    },
    /** The materials patched so far (structures with a sun page, submerged plants), for the page's report and the leak check. */
    get counts() { return {...counts, live: materials.size}; },
  };
}
