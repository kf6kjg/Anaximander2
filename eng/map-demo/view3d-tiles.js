// The tileset on the 3D page (ADR 0073): one 3DTilesRendererJS renderer for the index `tileset.json` names, with the page's plugins. The page
// builds a new one whenever the index changes (names inside it change with content, ADR 0058's viewer contract) and drops the old one once the
// new one has what the view needs.
import * as THREE from 'three';
import {TilesRenderer} from '3d-tiles-renderer/three';
import {GLTFExtensionsPlugin} from '3d-tiles-renderer/three/plugins';
import {MultipleContentsPlugin} from './view3d-multicontent.js';
import {PERIOD} from './view3d-skirt.js';
import {FRAGMENT_SHADER as SKIRT_FRAGMENT, VERTEX_SHADER as SKIRT_VERTEX} from './view3d-skirt-glsl.js';

export const ERROR_TARGET = 8; // screen-space error in pixels at which a tile is refined: the Cesium page's maximumScreenSpaceError
export const ANISOTROPY = 16;  // texture filtering for the drape seen at a low angle (the GPU's own limit applies)

// Primitive markers (docs/map-demo.md, 3D output conventions): `_ANAXWATER` is 1 on a region's water and 2 (plus a ripple strength) on an ocean
// primitive; `_ANAXPANE` marks a water side pane; `_ANAXSKIRT` is a skirt's depth in metres below its column's top (ADR 0075). three's glTF loader
// lower-cases custom attribute names.
export const WATER_ATTRIBUTE = '_anaxwater', PANE_ATTRIBUTE = '_anaxpane', SKIRT_ATTRIBUTE = '_anaxskirt';
export const OCEAN_MARKER = 1.5; // a value above this on `_ANAXWATER` is an ocean primitive

// The skirt material's uniforms, shared by every skirt: the engine origin modulo the strata's period (set by createTileset), and whether the strata draw.
export const skirtUniforms = {u_gridOffset: {value: new THREE.Vector2()}, u_strata: {value: 1}};

/**
 * The material that draws a skirt (ADR 0075): the drape read at the edge from a coarse mip, the depth gradient and the strata, per pixel
 * (view3d-skirt-glsl.js). It is built from the loader's own material for the primitive, which holds the tile's drape as `map` and the primitive's
 * sidedness (single-sided, like the terrain). A material with no `map` is left as it is.
 */
export function skirtMaterial(original) {
  if (!original.map || original.isRawShaderMaterial) return original;
  const material = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, vertexShader: SKIRT_VERTEX, fragmentShader: SKIRT_FRAGMENT, side: original.side,
    uniforms: {map: {value: original.map}, u_gridOffset: skirtUniforms.u_gridOffset, u_strata: skirtUniforms.u_strata}});
  material.name = 'anax-skirt';
  material.toneMapped = false;
  // The tile renderer disposes the textures it finds on a tile's materials, so the texture this one reads is named on it.
  material.map = original.map;
  original.dispose();
  return material;
}

/** Called for every tile's model as it is parsed: texture values pass through raw (display values), skirts get their own material, and water and panes are tagged for later passes. */
export function prepareModel(root) {
  root.traverse(mesh => {
    if (!mesh.isMesh) return;
    const marker = mesh.geometry.getAttribute(WATER_ATTRIBUTE);
    if (marker) mesh.userData.anaxKind = marker.array[0] >= OCEAN_MARKER ? 'ocean' : 'water';
    else if (mesh.geometry.getAttribute(PANE_ATTRIBUTE)) mesh.userData.anaxKind = 'pane';
    else if (mesh.geometry.getAttribute(SKIRT_ATTRIBUTE)) mesh.userData.anaxKind = 'skirt';
    const materials = Array.isArray(mesh.material) ? mesh.material : [mesh.material];
    for (const material of materials) {
      material.toneMapped = false;
      if (material.map) { material.map.colorSpace = THREE.NoColorSpace; material.map.anisotropy = ANISOTROPY; }
    }
    if (mesh.userData.anaxKind === 'skirt') mesh.material = skirtMaterial(mesh.material);
  });
}

export function createTileset({url, origin, loadSiblings = false, loadAncestors = true}) {
  const tiles = new TilesRenderer(url);
  // A world position plus this is a grid position modulo the strata's period (the strata repeat every PERIOD metres, so it is the same function).
  skirtUniforms.u_gridOffset.value.set(origin.x % PERIOD, origin.y % PERIOD);
  tiles.registerPlugin(new MultipleContentsPlugin({Group: THREE.Group}));
  tiles.registerPlugin(new GLTFExtensionsPlugin({metadata: true, rtc: false, autoDispose: false, plugins: [parser => {
    // The loader's default reads each embedded image through createImageBitmap from a blob: URL it fetch()es, which `connect-src 'self'`
    // refuses (and which decodes off the main thread in a way that cannot be told apart in a test). The img-element loader needs only
    // `img-src blob:` (ADR 0073).
    parser.textureLoader = new THREE.TextureLoader(parser.options.manager);
    return {name: 'ANAX_IMAGE_LOADER'};
  }]}));
  tiles.registerPlugin({name: 'ANAX_MATERIALS', processTileModel: prepareModel});
  tiles.errorTarget = ERROR_TARGET;
  // Ancestors are fetched so that coarse tiles draw while the view's own tiles arrive (the progressive first load of ADR 0059), and a parent stays on
  // screen until its children are in (the renderer's own rule). The siblings of a needed tile are not fetched "just in case", which more than
  // halves the bytes of a first view. `?load=lean` drops the ancestors too, for comparison.
  tiles.loadSiblings = loadSiblings;
  tiles.loadAncestors = loadAncestors;
  tiles.group.position.set(-origin.x, -origin.y, 0);
  tiles.group.updateMatrixWorld(true);

  const raycaster = new THREE.Raycaster();
  const down = new THREE.Vector3(0, 0, -1), from = new THREE.Vector3();
  return {
    tiles,
    group: tiles.group,
    get stats() { return tiles.stats; },
    /** Requests queued or in flight, and tiles being decoded: what the progress bar shows. */
    counts() { const s = tiles.stats; return {pending: s.queued + s.downloading, processing: s.parsing}; },
    /** The camera's view of the tiles; call once per frame before drawing. */
    update(camera, renderer) {
      tiles.setCamera(camera);
      tiles.setResolutionFromRenderer(camera, renderer);
      tiles.update();
    },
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
