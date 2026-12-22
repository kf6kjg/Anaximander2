// ADR 0087: caustics on structures and plants. The shared chunk and its patch of the materials' shaders, the controller's rules
// (which materials are patched, the define following the tier), and the stop lines' text checks (no sampler added to the water shader).
import assert from 'node:assert/strict';
import test from 'node:test';
import {CAUSTIC_CODES} from './view3d-caustics.js';
import {STRUCTURE_CAUSTIC_GLSL, SHARED_UNIFORMS, createStructureCaustics, patchStructureShader, sunTextureOf} from './view3d-structure-caustics.js';
import {CAUSTIC_GAIN_GLSL, DISPLAY_GLSL, LOOK_GLSL, fragmentShader} from './view3d-water-glsl.js';
import {AMBIENT_ATTRIBUTE, MODE_GRID, patchShader} from './view3d-plants.js';
import {TOP_FRAGMENT} from './view3d-field.js';

const samplers = text => (text.match(/uniform (?:highp )?sampler\w+ /g) ?? []).length;

test('one caustic model: the structures call the water shader\'s own gain, look tables and display step', () => {
  for (const kind of [false, true]) {
    const water = fragmentShader(kind);
    assert.ok(water.includes(CAUSTIC_GAIN_GLSL) && water.includes(LOOK_GLSL) && water.includes(DISPLAY_GLSL), 'the water shader holds the shared text');
  }
  assert.ok(STRUCTURE_CAUSTIC_GLSL.includes(CAUSTIC_GAIN_GLSL) && STRUCTURE_CAUSTIC_GLSL.includes(LOOK_GLSL) && STRUCTURE_CAUSTIC_GLSL.includes(DISPLAY_GLSL));
  assert.match(STRUCTURE_CAUSTIC_GLSL, /vec3 anaxCaustic\(vec3 shown, vec3 world, float share, float foot\)/);
  // Everything is behind the tier's define, and the preprocessor's conditionals balance.
  assert.match(STRUCTURE_CAUSTIC_GLSL.trim(), /^#ifdef CAUSTICS/);
  assert.match(STRUCTURE_CAUSTIC_GLSL.trim(), /#endif$/);
  let depth = 0;
  for (const line of STRUCTURE_CAUSTIC_GLSL.split('\n')) {
    if (/^#(ifdef|if|ifndef)\b/.test(line)) depth++;
    if (/^#endif\b/.test(line)) depth--;
    assert.ok(depth >= 0);
  }
  assert.equal(depth, 0);
});

test('the water shaders stay within the 16 samplers WebGL2 guarantees (the structure caustics added none; ADR 0094 the picture of the shares)', () => {
  // Counted from the text, which declares u_normal twice (the map, or the array with CAUSTICS): a surface and a pane bind 16 of 16 with MIRROR and FIELD on.
  assert.equal(samplers(fragmentShader(false)), 17);
  assert.equal(samplers(fragmentShader(true)), 17);
  for (const kind of [false, true]) assert.equal(new Set([...fragmentShader(kind).matchAll(/uniform (?:highp )?sampler\w+ (\w+)/g)].map(m => m[1])).size, 16);
  assert.equal(samplers(fragmentShader('ocean')), 14);
  assert.equal(samplers(fragmentShader('flat')), 8);
});

test('a structure material gains six samplers while a tier is drawn: the map, the sun page, the caustic array and the four tables', () => {
  assert.equal(samplers(STRUCTURE_CAUSTIC_GLSL), 5, 'the caustic array, the look, water, region and cell tables');
  // + the material's picture and its sun page: 7 of the 16 WebGL2 guarantees; a plant's light grid is one more.
  assert.ok(samplers(STRUCTURE_CAUSTIC_GLSL) + 3 <= 16);
});

const material = (extra = {}) => ({
  vertexShader: '#include <common>\nvoid main() {\n#include <begin_vertex>\n}', fragmentShader: '#include <common>\nvoid main() {\n#include <opaque_fragment>\n}', uniforms: {}, ...extra,
});

test('the patch gives the vertex shader the world position and the fragment the gain on the final colour, from the sun page or the plant light', () => {
  const sun = material();
  assert.equal(patchStructureShader(sun, 'sun'), true);
  assert.match(sun.vertexShader, /varying vec3 vAnaxWorld;/);
  assert.match(sun.vertexShader, /#ifdef USE_INSTANCING\s+anaxLocal = instanceMatrix \* anaxLocal;/);
  assert.match(sun.fragmentShader, /uniform sampler2D anaxSunMap;/);
  assert.match(sun.fragmentShader, /#ifdef USE_MAP\s+float anaxSunPage = texture\(anaxSunMap, vMapUv\)\.r;/);
  assert.match(sun.fragmentShader, /gl_FragColor\.rgb = anaxCaustic\(gl_FragColor\.rgb, vAnaxWorld, anaxSunPage, anaxFoot\);/);
  assert.match(sun.fragmentShader, /#include <opaque_fragment>\s+#ifdef CAUSTICS/);
  const plant = material();
  assert.equal(patchStructureShader(plant, 'plant'), true);
  assert.ok(!plant.fragmentShader.includes('anaxSunMap'));
  assert.match(plant.fragmentShader, /anaxCaustic\(gl_FragColor\.rgb, vAnaxWorld, anaxSunShare, anaxFoot\)/);
  // A shader without the chunks it patches is left as it is.
  const odd = {vertexShader: 'void main() {}', fragmentShader: 'void main() {}'};
  assert.equal(patchStructureShader(odd, 'sun'), false);
  assert.equal(odd.fragmentShader, 'void main() {}');
});

test('a submerged plant computes its sun share from its light split; a dry plant\'s shader is as it was', () => {
  const shader = () => ({vertexShader: '#include <common>\n#include <begin_vertex>', fragmentShader: '#include <common>\n#include <color_fragment>', uniforms: {}});
  const wet = shader(), dry = shader();
  assert.equal(patchShader(wet, MODE_GRID, true), true);
  assert.equal(patchShader(dry, MODE_GRID, false), true);
  assert.match(wet.fragmentShader, /float anaxSunShare = 0\.0;/);
  assert.match(wet.fragmentShader, /#ifdef CAUSTICS\s+anaxSunShare = anaxSunShareOf\(vColor\.rgb, vAnaxAmbient, anaxSample, vAnaxWater\);/);
  assert.ok(!dry.fragmentShader.includes('anaxSunShare = '), 'no share without the water tint');
  assert.ok(!dry.fragmentShader.includes('anaxSample'));
});

test('a sun page is the texture the primitive\'s property texture names for `sun`', () => {
  const page = {isTexture: true}, other = {isTexture: true};
  const mesh = (index) => ({userData: {structuralMetadata: {textures: [other, page], textureAccessors: [{definition: {properties: {sun: {index}}}}]}}});
  assert.equal(sunTextureOf(mesh(1)), page);
  assert.equal(sunTextureOf(mesh(7)), null);
  assert.equal(sunTextureOf({userData: {}}), null);
  const water = {userData: {structuralMetadata: {textures: [page], textureAccessors: [{definition: {properties: {depth: {index: 0}}}}]}}};
  assert.equal(sunTextureOf(water), null, 'a water tile\'s property texture has depth, not sun');
});

function fakeWater() {
  const listeners = [], uniforms = {};
  for (const name of SHARED_UNIFORMS) uniforms[name] = {value: name};
  return {uniforms, caustics: {tier: 'off'}, onCaustics: l => listeners.push(l), say: tier => listeners.forEach(l => l(tier))};
}
const THREE = {NoColorSpace: '', LinearMipmapLinearFilter: 1008, RedFormat: 1028};
const textured = (sun, extra = {}) => ({isMesh: true, userData: {anaxStructure: true, structuralMetadata: sun ? {textures: [sun], textureAccessors: [{definition: {properties: {sun: {index: 0}}}}]} : null},
  material: {map: {}, userData: {}, ...extra}});
const rootOf = (...meshes) => ({traverse: f => meshes.forEach(f)});

test('only a structure with a sun page, and a plant with the water tint, is patched; the define follows the tier', () => {
  const water = fakeWater(), sc = createStructureCaustics({THREE, water});
  const sun = {isTexture: true};
  const wet = textured(sun), dry = textured(null);
  const submerged = {isMesh: true, userData: {anaxStructure: true, anaxPlant: true}, material: {userData: {anaxPlantLight: {water: true}}}};
  const grove = {isMesh: true, userData: {anaxStructure: true, anaxPlant: true}, material: {userData: {anaxPlantLight: {water: false}}}};
  const other = {isMesh: true, userData: {}, material: {map: {}, userData: {}}};
  sc.adopt(rootOf(wet, dry, submerged, grove, other));
  assert.deepEqual(sc.counts, {structures: 1, plants: 1, live: 2});
  assert.equal(wet.material.anaxSunMap, sun, 'the sun page goes with the tile that owns it');
  assert.equal(sun.generateMipmaps, true);
  assert.equal(sun.minFilter, 1008, 'the page mips the property texture (the file may not)');
  assert.equal(sun.format, 1028, 'one byte a texel: only its red is read');
  assert.equal(dry.material.onBeforeCompile, undefined, 'a dry content is never patched');
  assert.equal(grove.material.onBeforeCompile, undefined, 'a plant above the water is never patched');
  assert.equal(other.material.onBeforeCompile, undefined);
  assert.ok(!('CAUSTICS' in wet.material.defines), 'tier off: no define, the program as it was');
  water.say('layers');
  assert.equal(wet.material.defines.CAUSTICS, CAUSTIC_CODES.layers);
  assert.equal(submerged.material.defines.CAUSTICS, CAUSTIC_CODES.layers);
  assert.equal(wet.material.needsUpdate, true);
  water.say('procedural');
  assert.equal(wet.material.defines.CAUSTICS, CAUSTIC_CODES.procedural);
  water.say('off');
  assert.ok(!('CAUSTICS' in wet.material.defines));
  // The compile hook patches the shader, shares the water's uniform objects, and keeps an earlier hook (the plants' light).
  let ran = 0;
  const m = {map: {}, userData: {}, onBeforeCompile: () => { ran++; }, customProgramCacheKey: () => 'plant'};
  const mesh = textured(sun); mesh.material = m;
  sc.adopt(rootOf(mesh));
  const shader = material();
  m.onBeforeCompile(shader);
  assert.equal(ran, 1);
  assert.equal(shader.uniforms.u_normal, water.uniforms.u_normal, 'the same uniform objects: one write serves the water and the structures');
  assert.equal(shader.uniforms.anaxSunMap.value, sun);
  assert.equal(m.customProgramCacheKey(), 'plant|anax-caustic-sun');
  // A second adoption of the same material does nothing.
  sc.adopt(rootOf(mesh));
  assert.equal(sc.counts.structures, 2);
});

test('a material adopted while a tier is drawn has its define at once, and release forgets it', () => {
  const water = fakeWater();
  water.caustics.tier = 'fine';
  const sc = createStructureCaustics({THREE, water}), mesh = textured({isTexture: true});
  sc.adopt(rootOf(mesh));
  assert.equal(mesh.material.defines.CAUSTICS, CAUSTIC_CODES.fine);
  sc.release(rootOf(mesh));
  assert.equal(sc.counts.live, 0);
  const field = {defines: undefined};
  sc.register(field);
  assert.equal(field.defines.CAUSTICS, CAUSTIC_CODES.fine, 'the fields\' top pass takes the define too');
  water.say('layers');
  assert.equal(field.defines.CAUSTICS, CAUSTIC_CODES.layers);
});

test('the fields\' top pass applies the gain by the same chunk, at its texel, from a sun page or a plant\'s light split', () => {
  assert.ok(TOP_FRAGMENT.includes(STRUCTURE_CAUSTIC_GLSL), 'the same chunk');
  assert.match(TOP_FRAGMENT, /if \(u_hasSun > 0\.5\) share = texture\(u_sunMap, vUv\)\.r;/);
  assert.match(TOP_FRAGMENT, /c = anaxCaustic\(c, vWorld, share, max\(length\(dFdx\(vWorld\)\), length\(dFdy\(vWorld\)\)\)\);/);
  assert.match(TOP_FRAGMENT, /share = anaxSunShareOf\(vColor\.rgb, vAnaxAmbient, vAnaxLight, vAnaxWater\);/);
  assert.equal(AMBIENT_ATTRIBUTE, '_ambient');
});
