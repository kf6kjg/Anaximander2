// The tileset on the 3D page (ADR 0073): one 3DTilesRendererJS renderer for the index `tileset.json` names, with the page's plugins. The page
// builds a new one whenever the index changes (names inside it change with content, ADR 0058's viewer contract) and drops the old one once the
// new one has what the view needs.
import * as THREE from 'three';
import {estimateBytesUsed} from 'three/addons/utils/BufferGeometryUtils.js';
import {TilesRenderer} from '3d-tiles-renderer/three';
import {GLTFExtensionsPlugin} from '3d-tiles-renderer/three/plugins';
import {MultipleContentsPlugin} from './view3d-multicontent.js';
import {buildHeightGrid, terrainClearance} from './view3d-occlusion.js';
import {isOceanNode, oceanSkipPlugin} from './view3d-ocean.js';
import {PERIOD} from './view3d-skirt.js';
import {FRAGMENT_SHADER as SKIRT_FRAGMENT, VERTEX_SHADER as SKIRT_VERTEX} from './view3d-skirt-glsl.js';
import {OLD_FLOOR, buildWalls, wallBoxPlugin} from './view3d-wall.js';
import {SIDE_LAP, SIDE_MIRROR_LAYER, buildOceanSides} from './view3d-ocean-sides.js';
import {STRUCTURE_LAYER, isPlant} from './view3d-field.js';
import {fitToBudget, modelBytes, tileWeights} from './view3d-budget.js';
import {prepareSunPage, sunTextureOf} from './view3d-structure-caustics.js';
import {preparePropertyPictures} from './view3d-water-pass.js';
import {plantLightPlugin} from './view3d-plants.js';

export const ERROR_TARGET = 8; // screen-space error in pixels at which a tile is refined: the Cesium page's maximumScreenSpaceError
export const ANISOTROPY = 16;  // texture filtering for the drape seen at a low angle (the GPU's own limit applies)

// Primitive markers (docs/map-demo.md, 3D output conventions): `_ANAXWATER` is 1 on a region's water (a value above 1.5 marked a ring or far ocean primitive of
// the layout before ADR 0078; the plain ocean has no marker and is known by its tileset node); `_ANAXPANE` marks a water side pane; `_ANAXSKIRT` marks the
// skirt primitive of the layout before ADR 0077 and 0078, which the page never draws (it builds its own walls) and is the name of the depth attribute of the
// walls it builds (metres below the column's top, ADR 0075). three's glTF loader lower-cases custom attribute names.
export const WATER_ATTRIBUTE = '_anaxwater', PANE_ATTRIBUTE = '_anaxpane', SKIRT_ATTRIBUTE = '_anaxskirt';
// What each tile weighed when it was loaded, for as long as the page lives: a tile's name carries its content's hash, so a rebuilt index knows them too.
const weights = tileWeights();
let tilesetCount = 0; // tilesets made, so a terrain stamp differs between the page's successive tilesets
export const OCEAN_MARKER = 1.5; // a value above this on `_ANAXWATER` is an ocean primitive

// The skirt material's uniforms, shared by every skirt: the engine origin modulo the strata's period (set by createTileset), and whether the strata draw.
// `u_clip` is the clipping plane (normal, constant: the side where n.x + constant >= 0 is kept; all zero for none) while a per-plane pass draws (view3d-planes.js),
// `u_clipUnder` a second one (a pane's mirror keeps what lies above the drawn ocean).
export const skirtUniforms = {u_gridOffset: {value: new THREE.Vector2()}, u_strata: {value: 1}, u_clip: {value: new THREE.Vector4()},
  u_clipUnder: {value: new THREE.Vector4()}};

/**
 * The material that draws a skirt (ADR 0075): the drape read at the edge from a coarse mip, the depth gradient and the strata, per pixel
 * (view3d-skirt-glsl.js). It reads `map`, the tile's drape (the terrain's own picture), and is single-sided: the walls face outward (ADR 0077). With no
 * `map` (a terrain that has a flat colour, as in a test fixture) the wall takes a single-sided copy of the terrain's own `material` instead.
 */
export function skirtMaterial(map, material = null) {
  if (!map) {
    const plain = material.clone();
    plain.side = THREE.FrontSide;
    plain.name = 'anax-skirt-plain';
    return plain;
  }
  const result = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: SKIRT_VERTEX, fragmentShader: SKIRT_FRAGMENT, side: THREE.FrontSide,
    uniforms: {map: {value: map}, u_gridOffset: skirtUniforms.u_gridOffset, u_strata: skirtUniforms.u_strata, u_clip: skirtUniforms.u_clip,
      u_clipUnder: skirtUniforms.u_clipUnder}});
  result.name = 'anax-skirt';
  result.toneMapped = false;
  // The tile renderer disposes the textures it finds on a tile's materials, so the texture this one reads is named on it.
  result.map = map;
  return result;
}

/** A flat array of a geometry attribute's values (a typed array it holds as it is; an interleaved or normalized one is read out). */
function flat(attribute, size) {
  if (!attribute.isInterleavedBufferAttribute && !attribute.normalized && attribute.itemSize === size && attribute.array instanceof Float32Array) return attribute.array;
  const out = new Float32Array(attribute.count * size);
  for (let i = 0; i < attribute.count; i++) for (let k = 0; k < size; k++) out[i * size + k] = [attribute.getX, attribute.getY, attribute.getZ][k].call(attribute, i);
  return out;
}

/**
 * The walls under a terrain mesh's border (ADR 0077), as a mesh of their own beside it (the same parent and local transform, so the same
 * frame), hung to `bottom`; null when the mesh has no walls to draw. The geometry belongs to the tile: the renderer records it, its material and the drape
 * it reads when the model is parsed and disposes them with the tile.
 */
function buildWallMesh(terrain, bottom) {
  const geometry = terrain.geometry, position = geometry.getAttribute('position'), uv = geometry.getAttribute('uv'), index = geometry.getIndex();
  if (!position || !index || position.itemSize !== 3 || (uv && uv.itemSize !== 2) || !terrain.parent) return null;
  // The server always writes the drape coordinates; a terrain without them (a flat-coloured fixture) gets walls with a zero coordinate, which its flat material ignores.
  const walls = buildWalls({positions: flat(position, 3), uvs: uv ? flat(uv, 2) : new Float32Array(position.count * 2), indices: index.array, bottom});
  if (walls.indices.length === 0) return null;
  const wallGeometry = new THREE.BufferGeometry();
  wallGeometry.setAttribute('position', new THREE.BufferAttribute(walls.positions, 3));
  wallGeometry.setAttribute('uv', new THREE.BufferAttribute(walls.uvs, 2));
  wallGeometry.setAttribute(SKIRT_ATTRIBUTE, new THREE.BufferAttribute(walls.depths, 1));
  wallGeometry.setIndex(new THREE.BufferAttribute(walls.indices, 1));
  const source = Array.isArray(terrain.material) ? terrain.material[0] : terrain.material;
  const mesh = new THREE.Mesh(wallGeometry, skirtMaterial(source.map, source));
  mesh.name = 'anax-wall';
  mesh.position.copy(terrain.position);
  mesh.quaternion.copy(terrain.quaternion);
  mesh.scale.copy(terrain.scale);
  mesh.userData.anaxKind = 'skirt';
  return mesh;
}

/**
 * The ocean's sides at a terrain mesh's border (view3d-ocean-sides.js), beside it as its walls are: [the side, which the water pass draws, and the same flat, which the
 * mirrors draw], or null where the tile has none. `sides` {ocean, waterIn, holds, colour}; the model is not in the scene yet, so its matrix is the tile's on the grid.
 */
function buildSideMeshes(terrain, sides) {
  const position = terrain.geometry.getAttribute('position'), index = terrain.geometry.getIndex();
  if (!position || !index || position.itemSize !== 3 || !terrain.parent) return null;
  terrain.updateWorldMatrix(true, false);
  // y up in the tile, turned upright on the grid and shifted: nothing else is a server's tile.
  const e = terrain.matrixWorld.elements;
  if (![1, 0, 0, 0, 0, 0, 1, 0, 0, -1, 0].every((c, i) => Math.abs(e[i] - c) < 1e-6)) return null;
  const built = buildOceanSides({positions: flat(position, 3), indices: index.array, offset: [e[12], e[13], e[14]], ocean: sides.ocean, waterIn: sides.waterIn, lap: SIDE_LAP});
  if (built.pieces === 0) return null;
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute('position', new THREE.BufferAttribute(built.positions, 3));
  geometry.setIndex(new THREE.BufferAttribute(built.indices, 1));
  const material = new THREE.MeshBasicMaterial({color: new THREE.Color(...sides.colour), side: THREE.FrontSide, toneMapped: false});
  material.name = 'anax-ocean-side-flat';
  const [side, mirrored] = ['side', 'side-mirrored'].map(kind => {
    const mesh = new THREE.Mesh(geometry, material);
    mesh.name = `anax-ocean-${kind}`;
    mesh.position.copy(terrain.position);
    mesh.quaternion.copy(terrain.quaternion);
    mesh.scale.copy(terrain.scale);
    mesh.userData.anaxKind = kind;
    mesh.visible = false; // until the water pass knows whether the ocean is drawn
    return mesh;
  });
  mirrored.layers.set(SIDE_MIRROR_LAYER);
  side.userData.anaxMirrored = mirrored;
  return [side, mirrored];
}

/** The display value (0..1) of a linear one: the server writes a flat colour as a glTF `baseColorFactor`, which is linear, and the page's materials hold display values. */
const toDisplay = c => (c <= 0.0031308 ? c * 12.92 : 1.055 * c ** (1 / 2.4) - 0.055);

/**
 * Called for every tile's model as it is parsed (`tile` is the tile; a tile with several contents parses each in turn, and `tile.internal.anaxContent` is
 * the index of the one being parsed, see view3d-multicontent.js): texture values pass through raw (display values), water and panes are tagged for later
 * passes, the server's skirt primitive (the one with `_ANAXSKIRT`) is dropped, and the terrain gets the page's own walls (ADR 0077). The terrain is the
 * first mesh of a tile's first content (the first primitive of the glb), when nothing marks it as water, a pane or the ocean; a tile with no content of
 * its own terrain (the ocean's, a structure's) gets no walls. `options.bottom` is the height the walls hang to (view3d-wall.js `wallBottom`) and
 * `options.walls` an object whose `built`, `dropped` and `triangles` counts the call adds to. With `options.sides` (buildSideMeshes) the terrain also gets the ocean's sides
 * where it lies in a pit, counted in `walls.sides`.
 */
export function prepareModel(root, options = {}, tile = null) {
  const bottom = options.bottom ?? OLD_FLOOR, counts = options.walls ?? {built: 0, dropped: 0, triangles: 0};
  const oceanNode = isOceanNode(tile);
  const meshes = [];
  root.traverse(mesh => { if (mesh.isMesh) meshes.push(mesh); });
  const dropped = [];
  for (const mesh of meshes) {
    const marker = mesh.geometry.getAttribute(WATER_ATTRIBUTE);
    if (marker) mesh.userData.anaxKind = marker.array[0] >= OCEAN_MARKER ? 'ocean' : 'water';
    else if (mesh.geometry.getAttribute(PANE_ATTRIBUTE)) mesh.userData.anaxKind = 'pane';
    else if (mesh.geometry.getAttribute(SKIRT_ATTRIBUTE)) { dropped.push(mesh); continue; }
    else if (oceanNode) mesh.userData.anaxKind = 'ocean'; // R's plain ocean tile has no marker: its node says what it is
    if (mesh.userData.anaxKind === 'water') preparePropertyPictures(THREE, mesh);
    const materials = Array.isArray(mesh.material) ? mesh.material : [mesh.material];
    for (const material of materials) {
      material.toneMapped = false;
      if (material.map) { material.map.colorSpace = THREE.NoColorSpace; material.map.anisotropy = ANISOTROPY; }
      // A flat colour (ADR 0078: the water, its panes and the plain ocean have no picture) is linear in the file and a display value here.
      else if (mesh.userData.anaxKind && material.color && !material.userData.anaxDisplayed) {
        material.color.r = toDisplay(material.color.r); material.color.g = toDisplay(material.color.g); material.color.b = toDisplay(material.color.b);
        material.userData.anaxDisplayed = true;
      }
    }
  }
  // The terrain: the first mesh of the first content, unmarked. Found before the server's skirt goes, which follows it in the glb.
  const terrain = (tile?.internal?.anaxContent ?? 0) === 0 ? meshes.find(mesh => !dropped.includes(mesh)) : null;
  for (const mesh of dropped) {
    // Never drawn and never uploaded: it leaves the scene before the renderer records the model's resources. Its texture is the terrain's, which stays.
    mesh.removeFromParent();
    mesh.geometry.dispose();
    for (const material of Array.isArray(mesh.material) ? mesh.material : [mesh.material]) material.dispose();
    counts.dropped++;
  }
  // The structures: every other unmarked mesh, also on the structure fields' layer (view3d-field.js), which draws them alone. The Linden
  // plants (ADR 0080) are among them: instanced species models, drawn in the opaque pass, hazed, fogged and reflected as any structure, and seen
  // through the water in the fields. Their leaves are cut at the mask, boolean as the viewers draw them and as 2D cuts at 128 (ADR 0082
  // amended): a fragment is kept whole or discarded, never alpha to coverage, so every pass (the opaque pass, its mirrors and refraction planes, the
  // fields) cuts alike and a kept leaf writes alpha 1 (three.js's opaque path), leaving the target's alpha the share of the pixel the scene covered.
  for (const mesh of meshes) {
    if (mesh === terrain || mesh.userData.anaxKind || dropped.includes(mesh)) continue;
    mesh.userData.anaxStructure = true;
    mesh.layers.enable(STRUCTURE_LAYER);
    if (isPlant(mesh)) {
      mesh.userData.anaxPlant = true;
      for (const material of Array.isArray(mesh.material) ? mesh.material : [mesh.material]) {
        material.alphaToCoverage = false;
        // Its mip levels keep the mask's coverage: made from its pixels once it is decoded (view3d-pictures.js, `preserveCoverage`).
        if (material.alphaTest > 0 && material.map) material.map.userData.anaxCutoff = material.alphaTest;
      }
    } else {
      const sun = sunTextureOf(mesh);
      if (sun) prepareSunPage(THREE, sun);
    }
  }
  if (terrain && !terrain.userData.anaxKind) {
    terrain.userData.anaxTerrain = true; // what the region tags' line of sight reads: terrain only, never structures, water or walls
    const wall = buildWallMesh(terrain, bottom);
    if (wall) {
      terrain.parent.add(wall);
      counts.built++;
      counts.triangles += wall.geometry.getIndex().count / 3;
    }
    const sides = options.sides ? buildSideMeshes(terrain, options.sides) : null;
    if (sides) {
      terrain.parent.add(...sides);
      counts.sides++;
    }
  }
}

// The library's measures of a geometry and a picture; a leaf's mip levels, which the page makes, are not counted once they are made (view3d-plants.js).
const measures = {geometryBytes: estimateBytesUsed, textureBytes: ({image, format, type, generateMipmaps, userData, isCompressedTexture, mipmaps}) => (!image ? 0
  : isCompressedTexture ? mipmaps.reduce((sum, level) => sum + THREE.TextureUtils.getByteLength(level.width, level.height, format, type), 0)
  : THREE.TextureUtils.getByteLength(image.width, image.height, format, type) * (generateMipmaps && userData.anaxCutoff === undefined ? 4 / 3 : 1))};

/**
 * The tileset. `onModel(root)` is called for every tile's model once it is loaded (the renderer's `load-model`, after prepareModel ran and after the
 * renderer recorded the tile's own geometries, materials and textures for disposal: the water pass adopts its meshes there), and
 * `onDispose(root)` when a loaded tile's model is disposed. A parse that is aborted (a tile dropped while it decodes) is never adopted.
 * With `skipOcean` (ADR 0076) the server's ocean nodes (ring, far and plain tiles) keep no content and are never fetched: the page draws the ocean.
 * `wallBottom` is the height the page's skirt walls hang to (ADR 0077; view3d-wall.js `wallBottom`), `sides` what the ocean's sides over pits are built from (`oceanSidesOf`), or null. `budget` is the most the view's tiles may
 * take (bytes, view3d-budget.js): a view that needs more is drawn with less detail. `pictures` (view3d-pictures.js) decodes and uploads the tiles' pictures, and
 * `prepare(root, alive)` makes a model's programs: a tile counts as loaded, and so takes its parent's place, only once both are done (ADR 0095); `alive()` turns
 * false when the tile is dropped meanwhile.
 */
export function createTileset({url, origin, budget, rootText = null, loadSiblings = false, loadAncestors = true, skipOcean = false, wallBottom = OLD_FLOOR, sides = null, pictures, prepare = async () => {}, onModel = null, onDispose = null}) {
  const tiles = new TilesRenderer(url);
  const oceanSkip = skipOcean ? oceanSkipPlugin() : null;
  if (oceanSkip) tiles.registerPlugin(oceanSkip);
  // A world position plus this is a grid position modulo the strata's period (the strata repeat every PERIOD metres, so it is the same function).
  skirtUniforms.u_gridOffset.value.set(origin.x % PERIOD, origin.y % PERIOD);
  tiles.registerPlugin(new MultipleContentsPlugin({Group: THREE.Group}));
  // The plants' baked light (ADR 0082): read from each plant content's `ANAX_plant_light` as it is parsed; `plantLight` counts it.
  const plantLight = {contents: 0, meshes: 0, grids: 0, bytes: 0};
  tiles.registerPlugin(new GLTFExtensionsPlugin({metadata: true, rtc: false, autoDispose: false, plugins: [parser => {
    // The loader's default reads each embedded image through createImageBitmap from a blob: URL it fetch()es, which `connect-src 'self'`
    // refuses. Ours takes the bytes, and only their size for now: the pictures are decoded and uploaded below, before the tile is shown (ADR 0095).
    parser.textureLoader = pictures.loader;
    parser.options.ktx2Loader = pictures.loader; // the pictures `KHR_texture_basisu` names (ADR 0096)
    return {name: 'ANAX_IMAGE_LOADER'};
  }, plantLightPlugin(THREE, plantLight)]}));
  // The walls (ADR 0077) hang to `wallBottom`, one height for the whole tileset; `walls` counts what the page built and the server's skirts it dropped.
  const walls = {built: 0, dropped: 0, triangles: 0, sides: 0};
  // Every node's box reaches down to the walls' bottom: the server's boxes start at the surface since ADR 0078 stopped shipping skirts, and a box
  // that stops there would let the renderer cull a coastal tile whose walls are in view.
  const boxes = wallBoxPlugin(wallBottom, sides ? {top: sides.ocean, holds: sides.holds} : {});
  tiles.registerPlugin(boxes);
  // Each time a tile is dropped its number goes up, so what still works on an earlier load of it can tell.
  const drops = new WeakMap(), dropsOf = tile => drops.get(tile) ?? 0;
  tiles.registerPlugin({name: 'ANAX_MATERIALS', disposeTile: tile => { drops.set(tile, dropsOf(tile) + 1); }, async processTileModel(root, tile) {
    prepareModel(root, {bottom: wallBottom, walls, sides}, tile);
    const loaded = dropsOf(tile), alive = () => dropsOf(tile) === loaded;
    if (!fitting.arrive(tile, modelBytes(root, measures))) return;
    try {
      await Promise.all([prepare(root, alive), pictures.upload(root, alive)]);
      await prepare(root, alive); // the page's settings may have changed during a long upload; nothing to do otherwise
    } catch (error) {
      console.warn('3D tile not prepared; it is drawn all the same', error);
    }
  }});
  // The index text the page already fetched is the renderer's root: the tiles, the look file and the revision come from one
  // read, and the renderer makes no second request that could fail or see another index.
  if (rootText !== null) tiles.registerPlugin({name: 'ANAX_ROOT', fetchData: target => target === url ? Promise.resolve(new Response(rootText, {headers: {'Content-Type': 'application/json'}})) : null});
  if (onModel) tiles.addEventListener('load-model', event => onModel(event.scene));
  if (onDispose) tiles.addEventListener('dispose-model', event => onDispose(event.scene));
  const fitting = fitToBudget(tiles, {budget, base: ERROR_TARGET, ancestors: loadAncestors, weights}); // sets the error target
  // Ancestors are fetched so that coarse tiles draw while the view's own tiles arrive (the progressive first load of ADR 0059), and a parent stays on
  // screen until its children are in (the renderer's own rule). All of them: version 0.5.5 also fetches a needed tile's siblings outside the view whenever
  // it fetches ancestors, whatever `loadSiblings` says. `?load=lean` drops both, for comparison.
  tiles.loadSiblings = loadSiblings;
  tiles.loadAncestors = loadAncestors;
  tiles.group.position.set(-origin.x, -origin.y, 0);
  tiles.group.updateMatrixWorld(true);

  // The terrain's height grids, made the first time a tag's line of sight needs a terrain mesh and kept with it: in the group's frame, which is the
  // grid's (the group sits at minus the origin), so they do not move when the origin does. `epoch` counts models loaded and disposed.
  const heightGrids = new WeakMap(), toGrid = new THREE.Matrix4(), point = new THREE.Vector3();
  let epoch = 0;
  const identity = ++tilesetCount;
  tiles.addEventListener('load-model', () => { epoch++; });
  tiles.addEventListener('dispose-model', () => { epoch++; });
  function gridOf(mesh) {
    if (heightGrids.has(mesh)) return heightGrids.get(mesh);
    const source = mesh.geometry.getAttribute('position'), index = mesh.geometry.getIndex();
    let grid = null;
    if (source && index && source.itemSize === 3) {
      tiles.group.updateMatrixWorld(true);
      mesh.updateWorldMatrix(true, false);
      toGrid.copy(tiles.group.matrixWorld).invert().multiply(mesh.matrixWorld);
      const positions = new Float32Array(source.count * 3);
      for (let i = 0; i < source.count; i++) { point.fromBufferAttribute(source, i).applyMatrix4(toGrid); positions.set([point.x, point.y, point.z], i * 3); }
      grid = buildHeightGrid({positions, indices: index.array});
    }
    heightGrids.set(mesh, grid);
    return grid;
  }
  const raycaster = new THREE.Raycaster();
  raycaster.layers.enableAll(); // the water pass's layer too: the highest drawn surface is the water's where there is water
  const down = new THREE.Vector3(0, 0, -1), from = new THREE.Vector3();
  return {
    tiles,
    group: tiles.group,
    /** The renderer's counters, and the budget's (view3d-budget.js `fitToBudget`): `detail`, `errorTarget`, `maxDepth`, `tileBytes` and `tileBudget`. */
    get stats() { return {...tiles.stats, ...fitting.stats}; },
    /** The server's ocean nodes the page dropped. */
    get oceanSkipped() { return oceanSkip?.skipped ?? 0; },
    /** The skirt walls the page built, the triangles in them and the server's skirt primitives it dropped, since the tileset was made. */
    get walls() { return {bottom: wallBottom, ...walls, boxesLowered: boxes.lowered}; },
    /** The plant contents whose baked light the page read, the plant meshes it lit, the trees' grids and their texture bytes. */
    get plantLight() { return {...plantLight}; },
    /**
     * Requests queued or in flight, and tiles being decoded or whose children wait to be read (the node queue): what the progress bar shows.
     * `unsettled` while tiles the view wants are refused, or more detail may yet be tried: the view is then not all loaded, though nothing is on its way.
     */
    counts() {
      const s = tiles.stats, nodes = tiles.processNodeQueue;
      return {pending: s.queued + s.downloading, processing: s.parsing + (nodes ? nodes.items.length + nodes.currJobs : 0), unsettled: s.refused > 0 || !fitting.settled};
    },
    /**
     * The camera's view of the tiles; call once per frame before drawing. `mirrors` [{camera, width, height}] are the mirrors' cameras: a
     * tile in any of their views is loaded and shown too, at the detail their pictures' sizes ask for, so a mirror shows what stands behind the eye
     * (a camera no longer listed is dropped).
     */
    update(camera, renderer, mirrors = []) {
      for (const other of [...tiles.cameras]) if (other !== camera && !mirrors.some(m => m.camera === other)) tiles.deleteCamera(other);
      tiles.setCamera(camera);
      tiles.setResolutionFromRenderer(camera, renderer);
      for (const view of mirrors) {
        tiles.setCamera(view.camera);
        tiles.setResolution(view.camera, view.width, view.height);
      }
      fitting.update(performance.now());
      tiles.update();
    },
    /**
     * A function `anchor => clearance` for the region tags: how far the line from `eye` to `anchor` (grid metres) clears the terrain of the drawn
     * tiles, negative where terrain stands above it, null where no terrain is drawn under the line (view3d-occlusion.js). Structures, water and walls
     * do not count. The grids of the drawn tiles are gathered on its first call.
     */
    terrainSight(eye) {
      let grids = null;
      return anchor => {
        if (!grids) {
          grids = [];
          for (const tile of tiles.activeTiles) tile.engineData?.scene?.traverse(mesh => { if (mesh.userData.anaxTerrain) { const grid = gridOf(mesh); if (grid) grids.push(grid); } });
        }
        return terrainClearance(grids, eye, anchor);
      };
    },
    /** A value that differs whenever the drawn terrain may have changed (a tile loaded, disposed, shown or hidden). */
    get terrainStamp() { return `${identity}:${epoch}:${tiles.activeTiles.size}`; },
    /** The grid height of the highest surface of the drawn tiles at (x, y), or null while none is drawn there. */
    sampleHeight(x, y) {
      raycaster.set(from.set(x - origin.x, y - origin.y, 8000), down);
      let best = null;
      for (const tile of tiles.activeTiles) {
        const scene = tile.engineData?.scene;
        if (!scene) continue;
        const hit = raycaster.intersectObject(scene, true)[0];
        if (hit && (best === null || hit.point.z > best)) best = hit.point.z;
      }
      return best;
    },
    dispose() { tiles.group.removeFromParent(); tiles.dispose(); },
  };
}
