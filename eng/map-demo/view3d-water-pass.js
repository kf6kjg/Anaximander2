// The water pass on the three.js page (ADR 0076): the plumbing of view3d-water-glsl.js. Region water surfaces (`_ANAXWATER` 1) and their side
// panes (`_ANAXPANE`) leave the opaque pass for a layer of their own, drawn after it over a copy of its colour (target B) with the page's shaders, which
// read the opaque pass's colour and depth (target A); the haze pass then reads B and both depths. With the pass off (`?water=off`, `setWater(false)`, no
// schema 3 look file or no normal map) the meshes keep the materials the tile carries and draw in the opaque pass: the baked water picture and the
// opaque pane ramp, as any 3D Tiles client shows them. The page's own ocean (view3d-ocean.js) shares its uniforms and shader.
//
// Ownership. The tile renderer records a tile's geometries, materials and textures (with the property textures) when it parses the tile,
// and disposes them with the tile; the pass adopts a tile's meshes only afterwards (on `load-model`), so what the renderer records is the tile's own
// baked water and pane materials and their pictures, and those go with the tile whether or not the pass ever drew them. What the pass makes is its
// own: a surface's material (one per mesh, disposed when its tile's model is) and the one pane material all panes share, which the renderer never sees
// and which lives as long as the pass, so it is compiled once. The ocean's sides over pits (`anaxKind` 'side', view3d-ocean-sides.js) share one more, made only for a
// grid that can have them. `THREE` is passed in, so Node can test the bookkeeping with stand-ins.
import {DEPTH_RANGE, GLINT_LEVELS, MAX_DEPTH_RANGE, REFRACTION_ON, lostVariance, waterTable, wavePhases} from './view3d-water.js';
import {OCEAN_VERTEX_SHADER, VERTEX_SHADER, fragmentShader} from './view3d-water-glsl.js';
import {CAUSTIC_ARRAY_LAYERS, CAUSTIC_BRACKETS, CAUSTIC_CODES, CAUSTIC_TIERS, causticArrayBytes, causticArrayLayer, causticUniforms, ladderCaustics} from './view3d-caustics.js';
import {planeKey} from './view3d-planes.js';
import {PANE_SLOTS, paneKey, panePlanesOf, viewShare} from './view3d-reflect.js';
import {wallBottom} from './view3d-wall.js';
import {hasOceanSides} from './view3d-ocean-sides.js';

/** The camera layer the water and panes are drawn on while the pass is on (the opaque pass draws layer 0). */
export const WATER_LAYER = 1;
const MODES = {terms: 2, glint: 3, mirror: 4, legs: 5, caustic: 6};
/**
 * The bed caustics' switch value (ADR 0087): true, 'on' or 'auto' follow the mirror ladder (ladderCaustics of view3d-caustics.js), false
 * or 'off' none, a tier's name ('layers', 'fine', 'procedural') pins it; null for anything else.
 */
export function causticTier(value) {
  if (value === true || value === 'on' || value === 'auto') return 'auto';
  if (value === false) return 'off';
  return typeof value === 'string' && CAUSTIC_TIERS.includes(value) ? value : null;
}
/** The tier drawn: none while asked off or without patterns, the ladder's while following it (`ladder` its tier), else the pinned tier. */
export const causticDrawnTier = (asked, ladder, ready) => (asked === 'off' || !ready ? 'off' : asked === 'auto' ? ladderCaustics(ladder) : asked);

const unit = channel => [0, 1, 2, 3].map(k => (k === channel ? 1 : 0));
/**
 * The pictures of a water mesh's properties (EXT_structural_metadata), or null without a depth: `depth` the texture whose red is the depth code, `shares` the
 * texture both shares are read from and `lit` and `sun` the mask of each on it: its channel, or (0, 0, 0, share) where the tile states one share for all its
 * water (the class property's `default`, ADR 0094; alpha reads 1). The depth, the lit share and the sun share were the red, green and blue of one picture
 * before ADR 0094: `shares` is then `depth`. A share the tile does not name at all is 0 (the sun share before the bed caustics).
 */
export function propertyPictures(mesh) {
  const metadata = mesh.userData.structuralMetadata;
  for (const {definition} of metadata?.textureAccessors ?? []) {
    const stored = definition?.properties, depth = metadata.textures?.[stored?.depth?.index];
    if (!depth) continue;
    const declared = metadata.schema?.classes?.[definition.class]?.properties;
    const shares = metadata.textures[stored.lit?.index] ?? metadata.textures[stored.sun?.index] ?? depth;
    const maskOf = name => {
      if (stored[name] && metadata.textures[stored[name].index] === shares) return unit(stored[name].channels?.[0] ?? 0);
      const everywhere = declared?.[name]?.default;
      return [0, 0, 0, Number.isFinite(everywhere) ? everywhere : 0];
    };
    return {depth, shares, lit: maskOf('lit'), sun: maskOf('sun')};
  }
  return null;
}

/**
 * Give a water mesh's property textures no more channels than their properties use (ADR 0094), a byte a texel each: the loader would hold every picture with
 * four. Called as the model is parsed, before the renderer counts the tile's bytes.
 */
export function preparePropertyPictures(THREE, mesh) {
  const metadata = mesh.userData.structuralMetadata, last = new Map();
  for (const {definition} of metadata?.textureAccessors ?? []) {
    for (const {index, channels} of Object.values(definition?.properties ?? {})) {
      const texture = metadata.textures?.[index];
      if (texture) last.set(texture, Math.max(last.get(texture) ?? 0, ...(channels ?? [0])));
    }
  }
  for (const [texture, channel] of last) {
    texture.colorSpace = THREE.NoColorSpace;
    if (channel < 2) texture.format = channel === 0 ? THREE.RedFormat : THREE.RGFormat;
  }
}

/**
 * The depth range a water mesh's tile states (metres: `extras.anaximander.depthRange` of its water primitive, which the loader keeps as the geometry's
 * `userData`; ADR 0076 amended 2026-12-21), or 0 where it states none, or no depth: its codes then reach DEPTH_RANGE.
 */
export function statedRange(mesh) {
  const range = mesh.geometry?.userData?.anaximander?.depthRange;
  return Number.isFinite(range) && range > 0 && range <= MAX_DEPTH_RANGE ? range : 0;
}

/**
 * What a water mesh's tile gives the bed trace: the drape (the terrain's own picture, mipmapped, read at the bed's hit) and the property
 * pictures (`propertyPictures`). The terrain is the mesh beside the water in the tile's glb that is neither water, a pane, the ocean nor a wall. Null without a
 * property texture or a drape: the server writes no `bed` property any more (ADR 0078), so a tile whose terrain has no picture has no bed to read.
 */
function bedOf(mesh) {
  const pictures = propertyPictures(mesh);
  if (!pictures) return null;
  let drape = null;
  for (const sibling of mesh.parent?.children ?? []) {
    if (!sibling.isMesh || sibling.userData.anaxKind) continue;
    const material = Array.isArray(sibling.material) ? sibling.material[0] : sibling.material;
    if (material?.map) { drape = material.map; break; }
  }
  return drape ? {pictures, drape} : null;
}

/**
 * The tile's south-west corner (grid metres, doubles) and side from a water mesh's drape coordinates (u = east / side, v = 1 - north / side over the
 * tile, docs/map-demo.md) and its world positions (the engine's world is the grid less `origin`), or null where they do not give one.
 */
export function tileFrame(positions, uvs, toWorld, origin) {
  const count = Math.min(positions.length / 3, uvs.length / 2);
  if (count < 2) return null;
  const at = i => toWorld([positions[3 * i], positions[3 * i + 1], positions[3 * i + 2]]);
  const a = at(0), ua = [uvs[0], uvs[1]];
  let best = 0, b = null;
  for (let i = 1; i < count; i++) {
    const d = Math.hypot(uvs[2 * i] - ua[0], uvs[2 * i + 1] - ua[1]);
    if (d > best) { best = d; b = i; }
  }
  if (b === null || !(best > 1e-6)) return null;
  const pb = at(b);
  const ub = [uvs[2 * b], uvs[2 * b + 1]];
  const size = Math.hypot(pb[0] - a[0], pb[1] - a[1]) / Math.hypot(ub[0] - ua[0], ub[1] - ua[1]);
  if (!(size > 0) || !Number.isFinite(size)) return null;
  return {x0: a[0] + origin.x - ua[0] * size, y0: a[1] + origin.y - (1 - ua[1]) * size, size};
}

/**
 * The planes of a water mesh's surfaces: one tile's water mesh holds a surface per water body, and a parent tile's merges its
 * children's, so one mesh can hold surfaces at several heights; an earlier version took the middle of its box's heights, a plane no surface lies on (20 and 40 m
 * gave 30 m), and drew its structure field there. `positions` the mesh's vertices (x, y, z triples), `toWorld` to world coordinates. Returns
 * [{height, x0, y0, x1, y1}] (world), one per plane key (view3d-planes.js), the largest by its box's area first.
 */
export function surfacePlanes(positions, toWorld) {
  const byKey = new Map();
  for (let i = 0; i + 2 < positions.length; i += 3) {
    const [x, y, z] = toWorld([positions[i], positions[i + 1], positions[i + 2]]);
    const key = planeKey(z), p = byKey.get(key);
    if (!p) byKey.set(key, {height: z, x0: x, y0: y, x1: x, y1: y});
    else { p.x0 = Math.min(p.x0, x); p.y0 = Math.min(p.y0, y); p.x1 = Math.max(p.x1, x); p.y1 = Math.max(p.y1, y); }
  }
  const area = p => (p.x1 - p.x0) * (p.y1 - p.y0);
  return [...byKey.values()].sort((a, b) => area(b) - area(a) || a.height - b.height);
}

/**
 * The slope variance the mip levels of a loaded normal map image lose (`lostVariance` of its pixels, read through a canvas), or [] where the
 * image cannot be read (no widening). `document` is passed in so Node can test without one.
 */
export function normalVariance(image, document = globalThis.document) {
  const rgb = normalPixels(image, document);
  return rgb ? lostVariance(rgb, image.width) : [];
}

/** A loaded square normal map image's bytes (rows from the image's top, three a texel), read through a canvas; null where it cannot be read. */
export function normalPixels(image, document = globalThis.document) {
  const width = image?.width, height = image?.height;
  if (!document || !(width > 0) || width !== height) return null;
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext('2d', {willReadFrequently: true});
  if (!context) return null;
  let rgba;
  try {
    context.drawImage(image, 0, 0);
    rgba = context.getImageData(0, 0, width, height).data;
  } catch {
    return null;
  }
  const rgb = new Uint8Array(width * height * 3);
  for (let i = 0; i < width * height; i++) { rgb[3 * i] = rgba[4 * i]; rgb[3 * i + 1] = rgba[4 * i + 1]; rgb[3 * i + 2] = rgba[4 * i + 2]; }
  return rgb;
}

/**
 * The normal texture array of the bed caustics: layer 0 the normal map (`rgb` as normalPixels reads it, `size` a side, put in GL's row
 * order as the page's 2D texture holds it), its mip levels the GPU's as the 2D texture's are; then each wave layer's pattern brackets (`patterns`,
 * causticPatterns of view3d-caustics.js, derived on the page from the same bytes and never shipped) at causticArrayLayer, whose levels are uploaded as
 * computed (box means: a GPU's own mip filter of the 16-bit pairs would mix the high and low bytes). Returns {texture, patterns} (the caller disposes
 * the texture), or null without patterns or where the GPU texture cannot be made. All at once; `causticTextureSteps` does the same a layer at a time.
 */
export function causticTexture(THREE, renderer, rgb, size, patterns) {
  if (!rgb || !patterns || patterns.size !== size || !renderer?.initTexture) return null;
  const steps = causticTextureSteps(THREE, renderer, size, causticArrayBytes(rgb, size, patterns), patterns);
  for (;;) { const step = steps.next(); if (step.done) return step.value; }
}

/** An array texture of the page's normal map's kind: `bytes` its level 0 (causticArrayBytes), `size` a side. */
function arrayTexture(THREE, size, bytes) {
  const texture = new THREE.DataArrayTexture(bytes, size, size, bytes.length / (size * size * 4));
  texture.format = THREE.RGBAFormat;
  texture.type = THREE.UnsignedByteType;
  texture.wrapS = texture.wrapT = THREE.RepeatWrapping;
  texture.magFilter = THREE.LinearFilter;
  texture.minFilter = THREE.LinearMipmapLinearFilter;
  texture.generateMipmaps = true;
  texture.colorSpace = THREE.NoColorSpace;
  texture.unpackAlignment = 1;
  texture.needsUpdate = true;
  return texture;
}

/**
 * What the caustics' shaders read until the patterns are traced (ADR 0095): the normal map alone in an array of one layer, {texture, patterns: null}. They then
 * draw the water as without caustics, and the same programs draw it with them once they arrive.
 */
export const plainCausticArray = (THREE, rgb, size) => ({texture: arrayTexture(THREE, size, causticArrayBytes(rgb, size, null)), patterns: null});

/** causticTexture in steps: a generator that uploads a layer or a layer's mip levels a step, giving the texels it sent, and returns {texture, patterns} or null. */
export function* causticTextureSteps(THREE, renderer, size, bytes, patterns) {
  const texture = arrayTexture(THREE, size, bytes);
  if (texture.source) texture.source.dataReady = false; // three.js makes the texture, its layers follow
  renderer.initTexture(texture);
  const gl = renderer.getContext(), handle = renderer.properties.get(texture).__webglTexture;
  if (!handle) { texture.dispose(); return null; }
  const send = (level, layer, side, data) => {
    renderer.state.bindTexture(gl.TEXTURE_2D_ARRAY, handle);
    renderer.state.pixelStorei(gl.UNPACK_FLIP_Y_WEBGL, false);
    renderer.state.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
    renderer.state.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.texSubImage3D(gl.TEXTURE_2D_ARRAY, level, 0, 0, layer, side, side, 1, gl.RGBA, gl.UNSIGNED_BYTE, data);
  };
  const layerBytes = size * size * 4;
  for (let layer = 0; layer * layerBytes < bytes.length; layer++) {
    send(0, layer, size, bytes.subarray(layer * layerBytes, (layer + 1) * layerBytes));
    renderer.state.unbindTexture();
    yield size * size;
  }
  renderer.state.bindTexture(gl.TEXTURE_2D_ARRAY, handle);
  gl.generateMipmap(gl.TEXTURE_2D_ARRAY); // the normal map's levels; the patterns' own replace what it made of them
  for (const [i, layer] of patterns.layers.entries()) for (const [j, bracket] of layer.brackets.entries()) {
    for (let L = 1; L < bracket.levels.length; L++) send(L, causticArrayLayer(i, j), size >> L, bracket.levels[L]);
    renderer.state.unbindTexture();
    yield size * size / 3;
  }
  renderer.state.unbindTexture();
  return {texture, patterns};
}

/**
 * The pass's controller. `haze` is the haze controller (view3d-haze.js), whose look textures, region window and camera frame the water shares.
 * `adopt(root)` takes a tile's model once it is loaded and `release(root)` as it is disposed; `setNormal(texture, table)` the water normal map
 * and its lost slope variance; `setMode(true | false | 'terms' | 'glint' | 'nosun')`; `update(engine)` before each frame. `active` is true while the pass draws.
 *
 * What the shaders are compiled for (REFRACT, MIRROR, LEGS, CAUSTICS) is asked for by the switches, the ladder and the haze pass, and drawn only once `gate(config)`
 * says that its programs are ready (ADR 0095; `programEntries(config)` are the programs); until then the pass goes on with what it draws, and before its first
 * config it is not `active`, so the tiles' own water shows. Without a gate every change is drawn at once. `force()` draws what is asked for, ready or not.
 * `gate.fielded(material, defines)` says the same of a material that gains or loses its structure field.
 */
export function createWaterPass({haze, THREE, gate = null}) {
  const U = value => ({value});
  const shared = {
    sceneColor: U(null), sceneDepth: U(null), u_lookTex: U(null), u_waterTex: U(null), u_regionTex: U(null), u_cellTex: U(null), u_skyTex: U(null),
    u_normal: U(null), u_nearFar: U(new THREE.Vector2(0.3, 150000)), u_reversed: U(0), u_res: U(new THREE.Vector2(1, 1)), u_tan: U(new THREE.Vector2(1, 1)),
    u_eyeToGrid: U(new THREE.Matrix3()), u_camLocal: U(new THREE.Vector3()), u_camRegion: U(new THREE.Vector2()), u_window: U(new THREE.Vector2()),
    u_void: U(0), u_voidCol: U(new THREE.Vector3(-2, 0, 0)), u_phase: U(new THREE.Vector2()), u_layer0: U(new THREE.Vector2()),
    u_layer1: U(new THREE.Vector2()), u_layer2: U(new THREE.Vector2()), u_refract: U(REFRACTION_ON), u_bottom: U(0), u_mode: U(1), u_background: U(new THREE.Vector3()),
    u_glintVar: U(new Array(GLINT_LEVELS).fill(0)), u_glintLevels: U(0), u_sun: U(1),
    // The drawn tier's pattern uniforms (causticUniforms of view3d-caustics.js; read while CAUSTICS is defined). u_causticTrace.x 0: none.
    u_causticCode: U(new THREE.Vector3(1, 1, 1)), u_causticFocal: U(new THREE.Vector3()), u_causticSpread: U(new THREE.Vector3()),
    u_causticWash: U(new THREE.Vector3()), u_causticBlend: U(Array.from({length: 3 * CAUSTIC_BRACKETS}, () => new THREE.Vector3())),
    u_causticTrace: U(new THREE.Vector2(0, 1)),
    // The engine's world to the camera region's local frame (x, y), which the structure and plant materials' caustic gain reads (the same
    // uniforms as the water's, shared; view3d-structure-caustics.js).
    u_structureOffset: U(new THREE.Vector3()),
    // The haze pass's fog boxes' heights and window columns, and the listed regions' columns, for the reflected leg's walk.
    u_zRange: U(new THREE.Vector2(1, -1)), u_rect: U(new THREE.Vector4(1, 1, 0, 0)), u_legRect: U(new THREE.Vector4(1, 1, 0, 0)),
  };
  const meshes = new Set();
  let sideMaterial = null, sidesShown = false; // the shared material of the ocean's sides over pits (`sides`), and whether they show
  let frustum = null, matrix, box, sphere; // made at the first `candidates` (the Node tests' stand-in THREE has none of them)
  // Drawn: visible up to a scene root (a mesh of a tile the renderer has detached is not in view, whatever its flags).
  const shown = object => {
    let o = object;
    for (; o.parent; o = o.parent) if (!o.visible) return false;
    return o.visible && o.isScene === true;
  };
  let parsed = null, waterTexture = null, normal = null, requested = true, mode = 1, hidden = false;
  // The caustic switch ('auto' follows the mirror ladder's tier `causticLadder`), the normal texture array ({texture, patterns} of
  // causticTexture, or null). The array replaces the 2D map in u_normal while a tier is drawn, with that tier's CAUSTICS define in every shader of the
  // pass (the flat ocean's too: they share the uniform).
  // Until the patterns are traced the array holds the map alone (`plainCausticArray`): the shaders are then the tier's and draw no caustics.
  let causticAsked = 'auto', causticLadder = 'off', caustic = null, causticSet = null;
  // What the shaders are compiled for: `asked` for and `drawn`. `ready` once anything may be drawn by the pass, `waiting` the config the gate holds back.
  const asked = {refract: REFRACTION_ON > 0, mirroring: false, legs: false};
  let drawn = {...asked, tier: 'off', ladder: 'off'}, ready = gate === null, waiting = null;
  const wanted = () => ({...asked, tier: causticDrawnTier(causticAsked, causticLadder, Boolean(caustic && normal)), ladder: causticLadder});
  // Kept in this order: it is part of the key three.js finds a program by.
  const definesOf = (config, fielded = false) => ({...(config.refract ? {REFRACT: 1} : {}), ...(config.mirroring ? {MIRROR: 1} : {}), ...(config.legs ? {LEGS: 1} : {}),
    ...(fielded && config.refract ? {FIELD: 1} : {}), ...(config.tier === 'off' ? {} : {CAUSTICS: CAUSTIC_CODES[config.tier]})});
  // The ocean's sides reflect no mirror: a plane of its own for each would cost more than all the rest of the frame.
  const sideDefines = config => definesOf({...config, mirroring: false});
  const flatDefines = config => (config.tier === 'off' ? {} : {CAUSTICS: CAUSTIC_CODES[config.tier]});
  // Whoever else compiles the caustic code (the structure and plant materials, the structure fields' top pass) hears of each change of tier.
  const causticListeners = [];
  const flats = new Set();
  // Each surface reads the refraction source of its own plane (view3d-planes.js; `bindRefraction`); the panes, which look into the water from the
  // side, read A, and bend fully.
  // The materials that bend the view (surfaces, panes, the ocean in the pass): the bend's code is compiled in only while refraction is on (REFRACT).
  const oceans = new Set();
  // The mirror's code likewise only while a reflection tier other than 'off' is in force (MIRROR), and the reflected leg's haze
  // only while the haze pass hazes (LEGS): SwiftShader pays for the walk's code on every water fragment even where a uniform skips it.
  // The structure field's trace likewise only in a material whose plane has a field this frame (FIELD; `anaxFielded`, set by bindField):
  // three.js keeps each variant's program, so a plane gaining or losing its field switches programs without compiling again.
  const bends = material => {
    material.defines = material.userData?.anaxSide ? sideDefines(drawn) : definesOf(drawn, Boolean(material.userData?.anaxFielded));
    return material;
  };
  /**
   * Draw what is asked for, or go on as it is while the gate holds the change back (`now`: whatever the gate says). The gate is asked once a frame (`ask`),
   * when every switch is in its place, not at each of them: it makes programs for what it is asked.
   */
  function refresh({now = false, ask = false} = {}) {
    const next = wanted();
    if (ready && Object.keys(next).every(name => next[name] === drawn[name])) waiting = null;
    else if (now || !gate || (ask && gate(next))) {
      const same = JSON.stringify(definesOf(next)) === JSON.stringify(definesOf(drawn)), tier = drawn.tier;
      drawn = next;
      waiting = null;
      shared.u_refract.value = drawn.refract ? 1 : 0;
      if (!same) {
        for (const material of shaders()) {
          // Behind the gate the FIELD programs are the ones ready (`programEntries`); bindField takes the field's part away again where it may.
          if (gate && !now && material.userData?.anaxFielded === false) material.userData.anaxFielded = true;
          bends(material);
          material.needsUpdate = true;
        }
        for (const material of flats) { material.defines = flatDefines(drawn); material.needsUpdate = true; }
      }
      if (tier !== drawn.tier) for (const listener of causticListeners) listener(drawn.tier);
      if (!ready) { ready = true; apply(); }
    } else waiting = next;
    syncPatterns();
  }
  /** Put u_normal and the caustic uniforms in the state the drawn tier reads. */
  function syncPatterns() {
    const tier = drawn.tier;
    shared.u_normal.value = tier === 'off' ? normal : caustic?.texture ?? null;
    // The procedural tier's octaves follow the layers as the full patterns do: it reads the 'layers' tier's uniforms.
    const key = tier === 'off' || !caustic?.patterns ? null : tier === 'procedural' ? 'layers' : tier;
    if (causticSet?.key !== key || causticSet?.patterns !== caustic?.patterns) {
      const u = key ? causticUniforms(caustic.patterns, key) : null;
      causticSet = {key, patterns: caustic?.patterns};
      shared.u_causticCode.value.set(...(u?.code ?? [1, 1, 1]));
      shared.u_causticFocal.value.set(...(u?.focal ?? [0, 0, 0]));
      shared.u_causticSpread.value.set(...(u?.spread ?? [0, 0, 0]));
      shared.u_causticWash.value.set(...(u?.wash ?? [0, 0, 0]));
      shared.u_causticBlend.value.forEach((v, q) => v.set(...(u?.blend[q] ?? [0, 0, 0])));
      shared.u_causticTrace.value.set(u?.trace ?? 0, u?.size ?? 1);
    }
  }
  let unfielded = 0; // materials whose change of FIELD waits for its program
  const fielded = (material, on) => {
    if (!material.userData || Boolean(material.userData.anaxFielded) === on || !ready) return;
    // With a field and no program for it yet, the bed alone is met; without one, the field's program finds none (its texel is 0).
    if (gate?.fielded && !gate.fielded(material, definesOf(drawn, on))) { unfielded++; return; }
    material.userData.anaxFielded = on;
    bends(material);
    material.needsUpdate = true;
  };
  /** Every material of the pass that shades water, for a change of its defines. */
  const shaders = () => {
    const all = new Set([paneMaterial, ...(sideMaterial ? [sideMaterial] : []), ...oceans]);
    for (const mesh of meshes) if (mesh.userData.anaxWaterShader) all.add(mesh.userData.anaxWaterShader);
    return all;
  };
  /** A material's structure field: its plane's field, the square (camera-region-local) and the structures' bounds; texel 0 for none. */
  const fieldUniforms = () => ({u_fieldTop: U(null), u_fieldColumns: U(null), u_fieldCoarse: U(null), u_field: U(new THREE.Vector4()), u_fieldFar: U(new THREE.Vector4()),
    u_fieldLo: U(new THREE.Vector4()), u_fieldHi: U(new THREE.Vector3())});
  /** Set a material's field uniforms from `field` (view3d-field.js `sourceFor`) or null. */
  const setField = (u, field) => {
    const rx = shared.u_camRegion.value.x * 256, ry = shared.u_camRegion.value.y * 256;
    u.u_fieldTop.value = field?.colours ?? null;
    u.u_fieldColumns.value = field?.columns ?? null;
    u.u_fieldCoarse.value = field?.coarse ?? null;
    if (!field) { u.u_field.value.set(0, 0, 0, 0); u.u_fieldFar.value.set(0, 0, 0, 0); return; }
    const {levels: [first, second], box, height} = field;
    u.u_field.value.set(first.x0 - rx, first.y0 - ry, first.texel, first.n);
    if (second) u.u_fieldFar.value.set(second.x0 - rx, second.y0 - ry, second.texel, second.n);
    else u.u_fieldFar.value.set(0, 0, 0, 0);
    u.u_fieldLo.value.set(box.x0 - rx, box.y0 - ry, box.z0, height);
    u.u_fieldHi.value.set(box.x1 - rx, box.y1 - ry, box.z1);
  };
  /** Set a material's property textures from `propertyPictures`, or none (null). */
  const setPictures = (u, pictures) => {
    u.u_propTex.value = pictures?.depth ?? null;
    u.u_shareTex.value = pictures?.shares ?? null;
    u.u_litMask.value.set(...(pictures?.lit ?? [0, 0, 0, 0]));
    u.u_sunMask.value.set(...(pictures?.sun ?? [0, 0, 0, 0]));
  };
  /** A material's own mirror uniforms: the mirror of its plane, its share and the height it was drawn at. */
  const mirrorUniforms = () => ({mirrorColor: U(null), mirrorDepth: U(null), u_mirrorOn: U(0), u_mirrorHeight: U(0)});
  const make = (pane, pictures = null) => {
    const material = bends(new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX_SHADER, fragmentShader: fragmentShader(pane),
      side: THREE.DoubleSide, depthTest: true, depthWrite: true, transparent: false,
      uniforms: {...shared, u_propTex: U(null), u_shareTex: U(null), u_litMask: U(new THREE.Vector4()), u_sunMask: U(new THREE.Vector4()), u_bedTex: U(null), u_tile: U(new THREE.Vector3()), u_depthRange: U(0), ...fieldUniforms(), ...mirrorUniforms(),
        // The panes' own mirrors (bindPaneMirrors), side by side in mirrorColor and mirrorDepth while u_paneMirror is 1.
        ...(pane ? {u_paneMirror: U(0), u_panePlane: U(Array.from({length: PANE_SLOTS}, () => new THREE.Vector4()))} : {})}}));
    setPictures(material.uniforms, pictures);
    // Behind a gate a material starts with the program that is waited for (`programEntries`), and sheds the field's part once the other is ready.
    if (gate) { material.userData.anaxFielded = true; bends(material); }
    material.name = pane ? 'anax-water-pane' : 'anax-water';
    material.toneMapped = false;
    return material;
  };
  const paneMaterial = make(true);
  // The ocean's own sides over pits: a pane whose water has no tile. Made when the look file first names a pit, or the first side arrives.
  const sides = () => {
    if (sideMaterial) return sideMaterial;
    sideMaterial = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: VERTEX_SHADER, fragmentShader: fragmentShader('side'),
      side: THREE.FrontSide, depthTest: true, depthWrite: true, transparent: false, uniforms: {...shared}});
    sideMaterial.userData = {anaxSide: true};
    bends(sideMaterial);
    sideMaterial.name = 'anax-ocean-side';
    sideMaterial.toneMapped = false;
    return sideMaterial;
  };
  // What programs are made for (`programEntries`): a surface's material that no tile owns, and a mesh with the attribute the shaders read.
  let probe = null, stand = null;
  function entry(key, defines, material = probe ??= make(false)) {
    return {key, defines, material, mesh: stand ??= new THREE.Mesh(new THREE.PlaneGeometry(2, 2))};
  }
  // The panes share one material: each sets its tile's bed (its water's) on it as it is drawn.
  const zero = new THREE.Vector3();
  function paneBeforeRender(renderer, scene, camera, geometry, material) {
    if (material !== paneMaterial) return;
    const water = this.userData.anaxWaterOf, tile = water?.userData.anaxTile;
    const u = paneMaterial.uniforms;
    setPictures(u, tile ? water.userData.anaxBed.pictures : null);
    u.u_bedTex.value = tile ? water.userData.anaxBed.drape : null;
    u.u_tile.value.copy(tile ? water.userData.anaxTileLocal : zero);
    u.u_depthRange.value = tile ? water.userData.anaxRange : 0;
    // Its water's plane's structure field.
    setField(u, water?.userData.anaxField ?? null);
    // The panes' own mirrors while any is drawn, else its water's mirror, if that plane has one this frame.
    const mirror = paneAtlas ?? water?.userData.anaxMirror ?? null;
    u.mirrorColor.value = mirror?.texture ?? null;
    u.mirrorDepth.value = mirror?.depthTexture ?? null;
    u.u_mirrorOn.value = paneAtlas ? 0 : mirror?.share ?? 0;
    u.u_mirrorHeight.value = paneAtlas ? 0 : mirror?.height ?? 0;
    u.u_paneMirror.value = paneAtlas ? 1 : 0;
    paneMaterial.uniformsNeedUpdate = true;
  }
  // The shared target of the panes' mirrors this frame (bindPaneMirrors), or null.
  let paneAtlas = null;
  // The pane planes of the panes in view (paneCandidates): each pane mesh's planes in grid metres, found once (panePlanesOf of view3d-reflect.js).
  let gridOrigin = {x: 0, y: 0};
  function planesOfPane(mesh) {
    if (mesh.userData.anaxPanePlanes) return mesh.userData.anaxPanePlanes;
    const water = mesh.userData.anaxWaterOf, position = mesh.geometry?.getAttribute('position');
    if (!water || !position) return (mesh.userData.anaxPanePlanes = []);
    mesh.updateWorldMatrix(true, false);
    water.updateWorldMatrix(true, false);
    const point = new THREE.Vector3(), grid = v => [v.x + gridOrigin.x, v.y + gridOrigin.y, v.z];
    if (!water.geometry.boundingBox) water.geometry.computeBoundingBox();
    const centre = grid(water.geometry.boundingBox.getCenter(point).applyMatrix4(water.matrixWorld));
    const index = mesh.geometry.index?.array ?? null;
    mesh.userData.anaxPanePlanes = panePlanesOf(i => grid(point.fromBufferAttribute(position, i).applyMatrix4(mesh.matrixWorld)), position.count, index, centre)
      .map(p => ({...p, key: paneKey(p.axis, p.coord, p.outward)}));
    return mesh.userData.anaxPanePlanes;
  }

  // The look textures and the region window are the haze pass's; the water table is the look file's water values.
  function sync(event = null) {
    const now = haze.parsed(), textures = haze.textures;
    // The listed regions' rectangle in the window (regionWindow's `regionRect`), where a reflected leg leaves for the void alone.
    if (event?.window?.regionRect) shared.u_legRect.value.set(...event.window.regionRect);
    if (now !== parsed) {
      parsed = now;
      waterTexture?.dispose();
      waterTexture = null;
      if (parsed?.water) {
        const table = waterTable(parsed);
        waterTexture = new THREE.DataTexture(table.data, table.width, table.height, THREE.RGBAFormat, THREE.FloatType);
        waterTexture.minFilter = waterTexture.magFilter = THREE.NearestFilter;
        waterTexture.colorSpace = THREE.NoColorSpace;
        waterTexture.generateMipmaps = false;
        waterTexture.needsUpdate = true;
      }
      shared.u_void.value = parsed?.void ?? 0;
      shared.u_bottom.value = wallBottom(parsed);
      if (parsed?.water && hasOceanSides(parsed)) sides();
    }
    shared.u_waterTex.value = waterTexture;
    shared.u_lookTex.value = textures?.look ?? null;
    shared.u_skyTex.value = textures?.sky ?? null;
    shared.u_regionTex.value = textures?.region ?? null;
    shared.u_cellTex.value = textures?.cell ?? null;
    if (parsed) shared.u_window.value.copy(haze.frame().window);
    apply();
  }
  haze.onWindow(sync);

  const isOn = () => Boolean(ready && requested && parsed?.water && waterTexture && normal && haze.textures?.region);
  /** Put one mesh in the state the pass asks for: the page's shader on the water layer, or the tile's own material in the opaque pass. */
  function place(mesh) {
    const on = isOn();
    const want = on ? mesh.userData.anaxWaterShader : mesh.userData.anaxBaked;
    if (want && mesh.material !== want) mesh.material = want;
    mesh.layers.set(on ? WATER_LAYER : 0);
    mesh.visible = mesh.userData.anaxKind === 'side' ? sidesShown : !hidden;
    if (mesh.userData.anaxMirrored) mesh.userData.anaxMirrored.visible = mesh.visible;
  }
  function apply() { for (const mesh of meshes) place(mesh); }

  /** The ocean's material (view3d-ocean.js): kind 'ocean' draws in the water pass over the scene, 'flat' into the opaque pass. */
  const oceanMaterial = (kind, uniforms) => {
    const material = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: OCEAN_VERTEX_SHADER, fragmentShader: fragmentShader(kind),
      side: THREE.DoubleSide, depthTest: true, depthWrite: true, transparent: false, uniforms});
    if (kind === 'ocean') oceans.add(bends(material));
    else { flats.add(material); material.defines = flatDefines(drawn); }
    material.name = `anax-ocean-${kind}`;
    material.toneMapped = false;
    return material;
  };

  return {
    layer: WATER_LAYER,
    /** The uniforms every shader of the pass shares (the ocean's own use them too). */
    uniforms: shared,
    oceanMaterial,
    get active() { return isOn(); },
    get requested() { return requested; },
    get mode() { return hidden ? 'hidden' : shared.u_sun.value === 0 ? 'nosun' : Object.keys(MODES).find(name => MODES[name] === mode) ?? null; },
    /** The slope variance each mip level of the normal map averages away (`lostVariance`, measured from the map when it is set). */
    get glintVariance() { return shared.u_glintVar.value.slice(0, shared.u_glintLevels.value); },
    get count() { return meshes.size; },
    /** Called for every tile's model once it is loaded (the renderer's `load-model`, after prepareModel tagged its meshes and the renderer recorded
     * the tile's own resources). A model never loaded (its parse was aborted) is never adopted. */
    adopt(root) {
      root.traverse(mesh => {
        const kind = mesh.isMesh ? mesh.userData.anaxKind : null;
        if (!['water', 'pane', 'side'].includes(kind) || meshes.has(mesh)) return;
        // The tile's own material (the renderer disposes it, and its picture, with the tile), kept as the fallback.
        mesh.userData.anaxBaked = mesh.material;
        mesh.userData.anaxWaterShader = kind === 'pane' ? paneMaterial : kind === 'side' ? sides() : make(false, propertyPictures(mesh));
        if (kind === 'water') {
          mesh.userData.anaxBed = bedOf(mesh);
          mesh.userData.anaxWaterShader.uniforms.u_bedTex.value = mesh.userData.anaxBed?.drape ?? null;
          mesh.userData.anaxRange = statedRange(mesh);
          mesh.userData.anaxWaterShader.uniforms.u_depthRange.value = mesh.userData.anaxRange;
        } else if (kind === 'pane') {
          // A pane's bed is its tile's: the water mesh beside it in the glb.
          mesh.userData.anaxWaterOf = (mesh.parent?.children ?? []).find(m => m.isMesh && m.userData.anaxKind === 'water') ?? null;
          mesh.userData.anaxPaneHook = mesh.onBeforeRender;
          mesh.onBeforeRender = paneBeforeRender;
        }
        meshes.add(mesh);
        place(mesh);
      });
    },
    /** Called for every loaded tile's model as it is disposed: the surface materials made here go with it; the tile's own go with the tile. */
    release(root) {
      root?.traverse(mesh => {
        if (!meshes.delete(mesh)) return;
        const shader = mesh.userData.anaxWaterShader;
        if (shader && shader !== paneMaterial && shader !== sideMaterial) shader.dispose();
        if (mesh.userData.anaxBaked) mesh.material = mesh.userData.anaxBaked;
        mesh.visible = true;
        if (mesh.userData.anaxPaneHook) mesh.onBeforeRender = mesh.userData.anaxPaneHook;
        for (const key of ['anaxWaterShader', 'anaxBed', 'anaxRange', 'anaxTile', 'anaxTileLocal', 'anaxWaterOf', 'anaxPaneHook', 'anaxMirror', 'anaxTop', 'anaxPlanes', 'anaxShare', 'anaxPanePlanes', 'anaxField']) delete mesh.userData[key];
      });
    },
    /** The materials the pass made that are alive: the shared ones of the panes and of the ocean's sides, and one per adopted surface (for the leak check). */
    get materials() { let n = sideMaterial ? 2 : 1; for (const mesh of meshes) if (mesh.userData.anaxKind === 'water') n++; return n; },
    /** Show the ocean's sides, or not: they are the ocean's, and drawn while it is. */
    showSides(on) {
      if (on === sidesShown) return;
      sidesShown = on;
      for (const mesh of meshes) if (mesh.userData.anaxKind === 'side') place(mesh);
    },
    /**
     * The water normal map and the slope variance its mip levels lose (`table`, from `normalVariance`; none: no widening). The caller owns the texture.
     */
    setNormal(texture, table = []) {
      normal = texture;
      if (!texture) caustic = null;
      const levels = Math.min(table.length, GLINT_LEVELS);
      shared.u_glintVar.value = Array.from({length: GLINT_LEVELS}, (_, i) => (i < levels ? table[i] : 0));
      shared.u_glintLevels.value = levels;
      refresh();
      apply();
    },
    /**
     * The normal texture array with the caustic patterns (causticTexture's {texture, patterns}, or null: no caustics). The page builds the
     * patterns after the map loads, so the array arrives later than the map. The caller owns the texture.
     */
    setCausticArray(causticArray) {
      caustic = normal ? causticArray : null;
      refresh();
    },
    /**
     * The bed caustics. `tier` is the tier drawn ('off' while off or without patterns), `requested` the switch (setCaustics: true, 'on' or
     * 'auto' follow the mirror ladder, false or 'off' none, or a tier's name pins it; false is returned for anything else), `ladder` the mirror ladder's
     * tier the pass follows, `layer` whether the patterns are in place.
     */
    get caustics() { return {tier: caustic?.patterns ? drawn.tier : 'off', requested: causticAsked, ladder: drawn.ladder, layer: Boolean(caustic?.patterns)}; },
    /**
     * What the pass draws: {refract, mirroring, legs, tier (the caustics' its shaders are compiled for, `caustics.tier` once the patterns are traced), ladder (the
     * mirror ladder's tier)}; `waiting` what the gate holds back, or null; `unfielded` how many materials wait for the program with or without their
     * structure field; `ready` whether the pass has drawn anything yet or may.
     */
    get config() { return {...drawn}; },
    get waiting() { return waiting && {...waiting}; },
    get unfielded() { return unfielded; },
    get ready() { return ready; },
    /** Draw what is asked for now, whether or not its programs are ready. */
    force() { refresh({now: true}); },
    /** A restored WebGL context has no programs: the pass waits for the gate again, and the tiles' own water shows until then. */
    restart() { ready = gate === null; waiting = null; apply(); },
    /**
     * The programs of the pass at `config`, as entries for view3d-programs.js. A surface and a pane are drawn with the FIELD program where their plane has a
     * structure field; that one also draws right without a field, so it is the one waited for. `both` adds the programs without the field's part.
     */
    programEntries(config, both = false) {
      return [entry('water', definesOf(config, true)), ...[...oceans].map(material => entry('ocean', definesOf(config), material)), entry('pane', definesOf(config, true), paneMaterial),
        ...(sideMaterial ? [entry('side', sideDefines(config), sideMaterial)] : []),
        ...(both && config.refract ? [entry('water', definesOf(config)), entry('pane', definesOf(config), paneMaterial)] : [])];
    },
    /** The flat ocean's program, drawn while the pass is off. */
    flatEntries: config => [...flats].map(material => entry('flat', flatDefines(config), material)),
    /** The program of a surface's or a pane's material with these defines (gate.fielded's). */
    entryFor: (material, defines) => (material === paneMaterial ? entry('pane', defines, paneMaterial) : entry('water', defines)),
    /** `listener(tier)` is called whenever the tier drawn changes ('off' for none). */
    onCaustics(listener) { causticListeners.push(listener); },
    setCaustics(value) {
      const tier = causticTier(value);
      if (tier === null) return false;
      causticAsked = tier;
      refresh();
      return true;
    },
    /** The mirror ladder's tier (view3d-reflect.js TIERS), which the caustics follow while their switch is 'auto'. */
    setCausticLadder(tier) {
      if (tier === causticLadder) return;
      causticLadder = tier;
      refresh();
    },
    /** Whether the view ray is bent (REFRACTION_ON by default). */
    get refraction() { return shared.u_refract.value > 0; },
    setRefraction(on) {
      asked.refract = Boolean(on);
      refresh();
    },
    /** Whether the mirror's code is compiled in (a reflection tier other than 'off'). */
    get mirroring() { return drawn.mirroring; },
    /** Whether the reflected leg's haze is compiled in (while the haze pass hazes). */
    get legs() { return drawn.legs; },
    setMirroring(on) {
      asked.mirroring = Boolean(on);
      refresh();
    },
    /** The mirror ladder's tier and whether it draws mirrors: setCausticLadder and setMirroring as one change. */
    setLadder(tier, on) {
      causticLadder = tier;
      asked.mirroring = Boolean(on);
      refresh();
    },
    /** The ocean's own mirror uniforms (view3d-ocean.js merges them into its material's). */
    mirrorUniforms,
    /**
     * Give each surface the mirror of its plane: `sourceFor(height)` {texture, depthTexture, share, height} or null (the sky alone). A pane
     * reads its water's as it is drawn.
     */
    bindMirror(sourceFor) {
      for (const mesh of meshes) {
        if (mesh.userData.anaxKind !== 'water') continue;
        const source = Number.isFinite(mesh.userData.anaxTop) ? sourceFor(mesh.userData.anaxTop) : null;
        mesh.userData.anaxMirror = source;
        const u = mesh.userData.anaxWaterShader?.uniforms;
        if (!u) continue;
        u.mirrorColor.value = source?.texture ?? null;
        u.mirrorDepth.value = source?.depthTexture ?? null;
        u.u_mirrorOn.value = source?.share ?? 0;
        u.u_mirrorHeight.value = source?.height ?? 0;
      }
    },
    /** true (the pass), false (the tiles' own water), 'terms' (the diagnostic: path, property depth, lit share), 'glint' (the glitter, the lit share,
     * the lobe's widening), 'mirror', 'legs' (the reflected leg's haze), 'caustic' (red k' / 4, green the bed's sun share,
     * blue the fade) or 'nosun' (the water without the sun's specular, a measurement switch). */
    setMode(next) {
      requested = Boolean(next);
      mode = MODES[next] ?? 1;
      shared.u_mode.value = mode;
      // 'nosun': the water as drawn, without the sun's specular; a measurement switch (the seam check: 2D tiles carry no view-dependent glitter).
      shared.u_sun.value = next === 'nosun' ? 0 : 1;
      // 'hidden': no region water and no side panes, in any pass, so what stands under water is seen as the tiles hold it; the ocean stays.
      hidden = next === 'hidden';
      apply();
    },
    sync,
    /** Before each frame: the camera's frame as the haze pass computed it this frame, the buffer size and the depth convention. */
    update(engine) {
      gridOrigin = engine.origin;
      // The reflected leg is hazed while the haze pass hazes (not off, not one of its diagnostics).
      asked.legs = haze.on && haze.mode === null;
      refresh({ask: true});
      if (!parsed) return; // the ocean reads these too while the pass itself is off
      const frame = haze.frame();
      shared.u_zRange.value.copy(frame.zRange);
      shared.u_rect.value.copy(frame.rect);
      shared.u_eyeToGrid.value.copy(frame.mat);
      shared.u_camLocal.value.copy(frame.camLocal);
      shared.u_camRegion.value.copy(frame.camRegion);
      shared.u_window.value.copy(frame.window);
      shared.u_voidCol.value.copy(frame.voidCol);
      shared.u_tan.value.copy(frame.tan);
      shared.u_nearFar.value.set(...engine.planes);
      shared.u_reversed.value = engine.reversed ? 1 : 0;
      shared.u_res.value.copy(engine.size);
      if (engine.clearColour) shared.u_background.value.set(...engine.clearColour);
      const phases = wavePhases(frame.camRegion.x, frame.camRegion.y);
      shared.u_phase.value.set(...phases.warp);
      phases.layers.forEach((phase, i) => shared[`u_layer${i}`].value.set(...phase));
      // The tiles' frames for the bed trace, relative to the camera's region in doubles, so single precision holds in the shader. A tile's
      // frame is found once its water is in the scene (its world matrix is then the tile's).
      const rx = frame.camRegion.x * 256, ry = frame.camRegion.y * 256, origin = engine.origin;
      shared.u_structureOffset.value.set(origin.x - rx, origin.y - ry, 0);
      for (const mesh of meshes) {
        if (mesh.userData.anaxKind !== 'water' || !mesh.userData.anaxBed) continue;
        if (!mesh.userData.anaxTile && shown(mesh)) {
          mesh.updateWorldMatrix(true, false);
          const position = mesh.geometry.getAttribute('position'), uv = mesh.geometry.getAttribute('uv');
          const point = new THREE.Vector3();
          mesh.userData.anaxTile = position && uv ? tileFrame(position.array, uv.array, ([x, y, z]) => {
            point.set(x, y, z).applyMatrix4(mesh.matrixWorld);
            return [point.x, point.y, point.z];
          }, origin) : null;
          mesh.userData.anaxTileLocal = new THREE.Vector3();
        }
        const tile = mesh.userData.anaxTile;
        if (!tile) continue;
        mesh.userData.anaxTileLocal.set(tile.x0 - rx, tile.y0 - ry, tile.size);
        const material = mesh.userData.anaxWaterShader;
        if (material && material !== paneMaterial) material.uniforms.u_tile.value.copy(mesh.userData.anaxTileLocal);
      }
    },
    /** The engine calls this with the opaque target before it draws the water layer. */
    bind(target) {
      shared.sceneColor.value = target.texture;
      shared.sceneDepth.value = target.depthTexture;
    },
    /**
     * The planes of the region water surfaces in view: [{key, height, distance, area, water, range}], one per plane key, at the nearest distance from the
     * camera to a surface at that height (`area` its share of the view; `water` the box of its surfaces, grid metres; `range` the deepest depth range of its tiles, which the structure field reaches to). A surface is in view when it and its ancestors are visible and its bounds meet the camera's frustum.
     */
    candidates(camera) {
      if (!frustum) { frustum = new THREE.Frustum(); matrix = new THREE.Matrix4(); box = new THREE.Box3(); sphere = new THREE.Sphere(); }
      frustum.setFromProjectionMatrix(matrix.multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse), camera.coordinateSystem,
        Boolean(camera.reversedDepth));
      const byKey = new Map();
      for (const mesh of meshes) {
        if (hidden || mesh.userData.anaxKind !== 'water' || !shown(mesh)) continue;
        const geometry = mesh.geometry;
        if (!geometry.boundingBox) geometry.computeBoundingBox();
        if (!geometry.boundingSphere) geometry.computeBoundingSphere();
        if (!frustum.intersectsObject(mesh)) continue;
        // Its largest surface's plane (a mesh can hold surfaces at several heights), found once: a tile does not move.
        if (!mesh.userData.anaxPlanes) {
          mesh.updateWorldMatrix(true, false);
          const e = mesh.matrixWorld.elements;
          const position = geometry.getAttribute('position');
          mesh.userData.anaxPlanes = position ? surfacePlanes(position.array, ([x, y, z]) => [e[0] * x + e[4] * y + e[8] * z + e[12],
            e[1] * x + e[5] * y + e[9] * z + e[13], e[2] * x + e[6] * y + e[10] * z + e[14]]) : [];
        }
        let plane = mesh.userData.anaxPlanes[0];
        if (!plane) {
          box.copy(geometry.boundingBox).applyMatrix4(mesh.matrixWorld);
          plane = {height: (box.min.z + box.max.z) / 2, x0: box.min.x, y0: box.min.y, x1: box.max.x, y1: box.max.y};
        }
        const height = plane.height;
        // The water's square in grid metres (the structure field covers the plane's water in view).
        const own = {x0: plane.x0 + gridOrigin.x, y0: plane.y0 + gridOrigin.y, x1: plane.x1 + gridOrigin.x, y1: plane.y1 + gridOrigin.y};
        mesh.userData.anaxTop = height;
        sphere.copy(geometry.boundingSphere).applyMatrix4(mesh.matrixWorld);
        const distance = Math.max(0, sphere.distanceToPoint(camera.position));
        // Its share of the view (the mirror goes to the most prominent water height).
        const area = viewShare(sphere.radius, sphere.center.distanceTo(camera.position));
        const key = planeKey(height), was = byKey.get(key);
        const water = was?.water ? {x0: Math.min(was.water.x0, own.x0), y0: Math.min(was.water.y0, own.y0), x1: Math.max(was.water.x1, own.x1),
          y1: Math.max(was.water.y1, own.y1)} : own;
        byKey.set(key, {key, height, distance: Math.min(distance, was?.distance ?? Infinity), area: area + (was?.area ?? 0), water,
          range: Math.max(was?.range ?? DEPTH_RANGE, mesh.userData.anaxRange ?? 0)});
      }
      return [...byKey.values()];
    },
    /**
     * The vertical planes of the panes in view: [{key, axis, coord, outward, area}] in grid metres, one per plane key, `area` the share of
     * the view of the plane's panes (rankPanePlanes of view3d-reflect.js chooses the ones the eye is outside of). Call `update` first (the engine's origin).
     */
    paneCandidates(camera) {
      if (!frustum) { frustum = new THREE.Frustum(); matrix = new THREE.Matrix4(); box = new THREE.Box3(); sphere = new THREE.Sphere(); }
      frustum.setFromProjectionMatrix(matrix.multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse), camera.coordinateSystem,
        Boolean(camera.reversedDepth));
      const byKey = new Map(), corner = new THREE.Vector3();
      for (const mesh of meshes) {
        if (mesh.userData.anaxKind !== 'pane' || !shown(mesh)) continue;
        if (!mesh.geometry.boundingSphere) mesh.geometry.computeBoundingSphere();
        if (!frustum.intersectsObject(mesh)) continue;
        for (const plane of planesOfPane(mesh)) {
          // The plane's rectangle in the engine's world (the grid less its origin in x and y).
          const c = plane.coord - (plane.axis === 0 ? gridOrigin.x : gridOrigin.y), o = plane.axis === 0 ? gridOrigin.y : gridOrigin.x;
          box.makeEmpty();
          for (const [along, z] of [plane.lo, plane.hi]) box.expandByPoint(plane.axis === 0 ? corner.set(c, along - o, z) : corner.set(along - o, c, z));
          if (box.isEmpty() || !frustum.intersectsBox(box)) continue;
          box.getBoundingSphere(sphere);
          const area = viewShare(sphere.radius, sphere.center.distanceTo(camera.position)), was = byKey.get(plane.key);
          byKey.set(plane.key, {key: plane.key, axis: plane.axis, coord: plane.coord, outward: plane.outward, area: area + (was?.area ?? 0)});
        }
      }
      return [...byKey.values()];
    },
    /**
     * Give the panes their planes' mirrors: `drawn` the planes drawn this frame [{key, slot, share, plane}] (view3d-planes.js
     * `drawnPlanes`), `source` the shared target ({texture, depthTexture}) or null (none: each pane reads its water's mirror).
     */
    bindPaneMirrors(drawn, slots, source) {
      const u = paneMaterial.uniforms;
      paneAtlas = drawn.length && source ? {texture: source.texture, depthTexture: source.depthTexture} : null;
      const rx = shared.u_camRegion.value.x * 256, ry = shared.u_camRegion.value.y * 256;
      u.u_panePlane.value.forEach(v => v.set(0, 0, 0, 0));
      if (!paneAtlas) return;
      for (const {slot, share, plane} of drawn) {
        if (slot >= slots || slot >= PANE_SLOTS) continue;
        u.u_panePlane.value[slot].set(plane.axis, plane.coord - (plane.axis === 0 ? rx : ry), plane.outward, share);
      }
    },
    /**
     * Give each surface the structure field of its plane: `sourceFor(height)` (view3d-field.js) or null (no field: the bed alone). A
     * pane reads its water's as it is drawn. Call after `update` (the camera's region).
     */
    bindField(sourceFor) {
      let any = false;
      unfielded = 0;
      for (const mesh of meshes) {
        if (mesh.userData.anaxKind !== 'water') continue;
        const field = Number.isFinite(mesh.userData.anaxTop) ? sourceFor(mesh.userData.anaxTop) : null;
        mesh.userData.anaxField = field;
        any ||= Boolean(field);
        const material = mesh.userData.anaxWaterShader;
        if (!material) continue;
        setField(material.uniforms, field);
        fielded(material, Boolean(field));
      }
      // The panes share one material: it traces while any plane has a field (a pane whose water has none meets nothing).
      fielded(paneMaterial, any);
    },
  };
}
