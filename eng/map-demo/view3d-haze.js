// The haze and sky pass on the three.js page (ADR 0064 and 0073): one full-screen material that reads the opaque target's colour and depth
// and draws the result to the screen. Its arithmetic is view3d-aerial-glsl.js, which is view3d-aerial.js in GLSL; this file is the plumbing: the look
// tables as textures, the camera's frame in doubles, the region window that follows the pivot and the diagnostic modes of `anax3d.setAerial`.
import * as THREE from 'three';
import {SKY_COLUMNS, SKY_ROWS, WINDOW, horizonColour, lookTable, regionWindow, skyTable} from './view3d-aerial.js';
import {FRAGMENT_SHADER} from './view3d-aerial-glsl.js';

/** The diagnostics `setAerial` takes besides on and off: 'sky' no haze (the drawn colour, or the sky where nothing was drawn), 'mask' and 'haze' (see the shader). */
export const MODES = {sky: 1, mask: 2, haze: 3};

const VERTEX = `in vec3 position; in vec2 uv; out vec2 v_textureCoordinates;
void main() { v_textureCoordinates = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }`;

// A data texture read by texelFetch (nearest) or, for the sky, interpolated.
function dataTexture(width, height, array, type, filter = THREE.NearestFilter) {
  const texture = new THREE.DataTexture(array, width, height, THREE.RGBAFormat, type);
  texture.minFilter = texture.magFilter = filter;
  texture.wrapS = texture.wrapT = THREE.ClampToEdgeWrapping;
  texture.colorSpace = THREE.NoColorSpace;
  texture.generateMipmaps = false;
  texture.flipY = false;
  texture.needsUpdate = true;
  return texture;
}

// What the pass's program is made for before it is drawn: the engine draws the material on a square of its own.
const standIn = new THREE.Mesh(new THREE.PlaneGeometry(2, 2));

/**
 * The pass's controller. `set(parsed, name, pivot)` gives it a parsed look file (or null to remove the pass), `setMode` is the page's `setAerial`
 * argument (true, false or a diagnostic name), and `update(camera, grid, pivot, planes, reversed)` is called before each frame with the camera as the
 * frame draws it: `grid` is its position in grid metres (doubles), `pivot` the view's pivot, `planes` the frame's [near, far] and `reversed` whether
 * the depth buffer is reversed. `material` is what the engine draws to the screen, or null when the pass is not on.
 */
export function createHaze() {
  let parsed = null, textures = null, material = null, windowOrigin = null, name = null, mode = true, dropped = 0;
  const listeners = [];
  const st = {
    mat: new THREE.Matrix3(), camLocal: new THREE.Vector3(), camRegion: new THREE.Vector2(), tan: new THREE.Vector2(), window: new THREE.Vector2(),
    zRange: new THREE.Vector2(1, -1), rect: new THREE.Vector4(1, 1, 0, 0), voidCol: new THREE.Vector3(-2, 0, 0), background: new THREE.Vector3(),
    nearFar: new THREE.Vector2(0.3, 150000),
  };

  // The region window and cell atlas exist from the moment a look file is set, so a frame drawn before the first update never binds an undefined texture.
  function buildWindow(centre) {
    const origin = [centre[0] - WINDOW / 2, centre[1] - WINDOW / 2];
    const w = regionWindow(parsed, origin);
    textures.region?.dispose();
    textures.cell?.dispose();
    textures.region = dataTexture(WINDOW, WINDOW, w.table, THREE.FloatType);
    textures.cell = dataTexture(w.atlasSide, w.atlasSide, w.atlas, THREE.UnsignedByteType);
    if (w.dropped && w.dropped !== dropped) console.warn(`3D aerial perspective: ${w.dropped} parcel-split regions near the view use one look each`);
    dropped = w.dropped;
    windowOrigin = origin;
    st.zRange.set(w.zRange[0], w.zRange[1]);
    st.rect.set(...w.rect);
    st.voidCol.set(...w.voidColumn);
    st.window.set(origin[0], origin[1]);
    if (material) {
      material.uniforms.u_regionTex.value = textures.region;
      material.uniforms.u_cellTex.value = textures.cell;
    }
    // The page's water reads the same window.
    for (const listener of listeners) listener({parsed, window: w, origin});
  }

  function dispose() {
    if (textures) for (const texture of Object.values(textures)) texture?.dispose();
    material?.dispose();
    textures = material = windowOrigin = null;
  }

  return {
    set(file, fileName = null, pivot = [0, 0]) {
      dispose();
      parsed = file;
      name = file ? fileName : null;
      dropped = 0;
      if (!parsed) return;
      const looks = lookTable(parsed);
      textures = {
        look: dataTexture(looks.width, looks.height, looks.data, THREE.FloatType),
        sky: dataTexture(SKY_COLUMNS, SKY_ROWS, skyTable(parsed), THREE.UnsignedByteType, THREE.LinearFilter),
      };
      const horizon = horizonColour(parsed);
      st.background.set(horizon[0] / 255, horizon[1] / 255, horizon[2] / 255);
      const U = value => ({value});
      material = new THREE.RawShaderMaterial({
        glslVersion: THREE.GLSL3, vertexShader: VERTEX, fragmentShader: FRAGMENT_SHADER, depthTest: false, depthWrite: false,
        uniforms: {
          colorTexture: U(null), depthTexture: U(null), u_lookTex: U(textures.look), u_regionTex: U(null), u_cellTex: U(null), u_skyTex: U(textures.sky),
          u_nearFar: U(st.nearFar), u_reversed: U(0), u_tan: U(st.tan), u_eyeToGrid: U(st.mat), u_camLocal: U(st.camLocal), u_camRegion: U(st.camRegion),
          u_window: U(st.window), u_void: U(parsed.void), u_zRange: U(st.zRange), u_rect: U(st.rect), u_voidCol: U(st.voidCol), u_mode: U(0),
          u_background: U(st.background),
          // While the page's water pass draws, region water writes no opaque depth; the pass reads the water's own depth (`waterDepthTexture`,
          // which the engine binds) and ends a sightline at it, and a colour without any depth is taken as water ending at its plane (setWater below).
          u_waterTiles: U(0), u_waterDepth: U(0), waterDepthTexture: U(null),
        },
      });
      material.name = 'anax-haze';
      buildWindow([Math.floor(pivot[0] / 256), Math.floor(pivot[1] / 256)]);
    },
    /** Whether the page's water pass draws this frame: the haze then reads the water's depth and colour without depth is water. */
    setWater(on) {
      if (!material) return;
      material.uniforms.u_waterTiles.value = on ? 1 : 0;
      material.uniforms.u_waterDepth.value = on ? 1 : 0;
    },
    /** True (the pass), false (off), or one of MODES' names. */
    setMode(next) { mode = next in MODES ? next : Boolean(next); },
    get mode() { return typeof mode === 'string' ? mode : null; },
    get requested() { return Boolean(mode); },
    /** The pass is drawing: a look file is loaded and the page has not turned it off. */
    get on() { return Boolean(parsed && material && mode); },
    get material() { return this.on ? material : null; },
    get textures() { return textures; },
    /** The pass's program, as an entry for view3d-programs.js; none without a look file. */
    programEntries: () => (material ? [{key: 'haze', material, mesh: standIn}] : []),
    parsed: () => parsed,
    /** The sky's horizon colour (bytes): the page's clear colour behind silhouettes while the pass is on, else null. */
    get background() { return this.on ? horizonColour(parsed) : null; },
    state: () => ({file: name, looks: parsed?.looks.length ?? 0, regions: parsed?.regions.size ?? 0, dropped, ocean: parsed?.ocean ?? null}),
    frame: () => st,
    onWindow(listener) { listeners.push(listener); },
    /** The water height (grid metres) of the listed region under a grid point, or null. */
    waterAt: (x, y) => parsed?.regions.get(`${Math.floor(x / 256)},${Math.floor(y / 256)}`)?.water ?? null,
    update(camera, grid, pivot, planes, reversed) {
      if (!parsed || !material) return;
      // camera.matrixWorld is eye -> engine world (grid metres less the engine's origin, no scale): its rotation is eye -> grid.
      const e = camera.matrixWorld.elements;
      st.mat.set(e[0], e[4], e[8], e[1], e[5], e[9], e[2], e[6], e[10]);
      const rx = Math.floor(grid[0] / 256), ry = Math.floor(grid[1] / 256);
      st.camRegion.set(rx, ry);
      st.camLocal.set(grid[0] - rx * 256, grid[1] - ry * 256, grid[2]);
      const ty = Math.tan(THREE.MathUtils.degToRad(camera.fov) / 2);
      st.tan.set(ty * camera.aspect, ty);
      st.nearFar.set(planes[0], planes[1]);
      // The window follows the pivot: rebuilt when its region leaves the window's middle half.
      const cx = Math.floor(pivot[0] / 256), cy = Math.floor(pivot[1] / 256);
      if (!windowOrigin || Math.abs(cx - windowOrigin[0] - WINDOW / 2) > WINDOW / 4 || Math.abs(cy - windowOrigin[1] - WINDOW / 2) > WINDOW / 4) buildWindow([cx, cy]);
      material.uniforms.u_reversed.value = reversed ? 1 : 0;
      material.uniforms.u_mode.value = MODES[mode] ?? 0;
    },
  };
}
