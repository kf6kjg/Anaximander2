// The 3D page's three.js engine (ADR 0073): the renderer, the opaque target with its depth texture, the camera that follows the orbit view, and the
// depth readback behind picking. Nothing here knows tiles, looks or controls.
//
// Colours are display values end to end: colour management is off, textures are read raw, materials are unlit, and the canvas gets the
// target's values as they are (the 2D map's colours, ADR 0058).
//
// Depth strategy (ADR 0073): reversed floating-point depth (`EXT_clip_control` with a 32-bit float depth texture) when the browser has it,
// else a 24-bit depth buffer; both use the per-frame near and far of `nearFar`. `?depth=standard` forces the second.
import * as THREE from 'three';
import {basis, cameraPosition} from './view3d-controls.js';
import {DEPTH_TOLERANCE_GLSL, nearFar, viewDepth} from './view3d-logic.js';
import {SHELF_LAYER} from './view3d-shelf.js';

THREE.ColorManagement.enabled = false;

const FULL_SCREEN = new THREE.PlaneGeometry(2, 2);
const VERTEX = 'in vec3 position; in vec2 uv; out vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }';

export function createEngine({stage, depth = 'auto'}) {
  // Not premultiplied: the opaque target is cleared to the background at alpha 0 (its resolved alpha is the share of a pixel the opaque pass covered),
  // and three.js would otherwise clear to black (it premultiplies the clear colour by its alpha). The canvas has no alpha either way.
  const renderer = new THREE.WebGLRenderer({antialias: false, premultipliedAlpha: false, powerPreference: 'high-performance', reversedDepthBuffer: depth !== 'standard'});
  renderer.outputColorSpace = THREE.LinearSRGBColorSpace;
  renderer.autoClear = false;
  renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
  const reversed = Boolean(renderer.capabilities.reversedDepthBuffer);
  renderer.capabilities.getMaxAnisotropy(); // asked for once, now: at the first picture's upload the answer could wait for a shader compile (ADR 0095)
  const floatTargets = renderer.extensions.has('EXT_color_buffer_float');
  stage.append(renderer.domElement);
  const scene = new THREE.Scene();
  const camera = new THREE.PerspectiveCamera(60, 1, 0.3, 150000);
  camera.up.set(0, 0, 1);
  let origin = {x: 0, y: 0};
  const size = new THREE.Vector2();
  let target = null, waterTarget = null;
  const DEFAULT_BACKGROUND = 0x25484e;
  let background = new THREE.Color(DEFAULT_BACKGROUND);

  // The opaque pass draws into a 4x multisampled target with a depth texture, which is then shown on the canvas. Later passes (haze, water) read
  // this colour and depth.
  const depthTextureOf = () => {
    const depthTexture = new THREE.DepthTexture(size.x, size.y, reversed ? THREE.FloatType : THREE.UnsignedIntType);
    depthTexture.minFilter = depthTexture.magFilter = THREE.NearestFilter;
    return depthTexture;
  };
  function makeTarget() {
    renderer.getDrawingBufferSize(size);
    for (const old of [target, waterTarget]) { old?.depthTexture?.dispose(); old?.dispose(); }
    target = new THREE.WebGLRenderTarget(size.x, size.y, {samples: 4, depthTexture: depthTextureOf(), minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter,
      colorSpace: THREE.NoColorSpace});
    // The water pass draws over a copy of the opaque colour into B, with a depth of its own: the nearest water fragment of each pixel wins, and
    // the haze pass and picking read where the water is.
    waterTarget = new THREE.WebGLRenderTarget(size.x, size.y, {depthTexture: depthTextureOf(), minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter,
      colorSpace: THREE.NoColorSpace});
  }
  function resize() {
    const width = Math.max(1, stage.clientWidth), height = Math.max(1, stage.clientHeight);
    renderer.setSize(width, height, false);
    camera.aspect = width / height;
    camera.updateProjectionMatrix();
    makeTarget();
    version++; // the new targets hold nothing drawn with this projection: a pick redraws first
  }

  const show = new THREE.Mesh(FULL_SCREEN, new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, depthTest: false, depthWrite: false,
    uniforms: {image: {value: null}}, vertexShader: VERTEX,
    fragmentShader: 'precision highp float; uniform sampler2D image; in vec2 vUv; out vec4 color; void main() { color = vec4(texture(image, vUv).rgb, 1.0); }'}));
  show.frustumCulled = false;
  const plain = show.material;
  // The water pass's start: A's colour copied into B, and B's depth set to A's pushed back by the water's depth tolerance (`depthTolerance`
  // of view3d-logic.js: max(2 cm, 2e-4 of the distance), and with the 24-bit buffer at least two of its steps), so the hardware depth test drops
  // water hidden behind the opaque scene before it is shaded; the water shader passes A's colour through where a fragment lies farther behind than that.
  // Where A drew nothing, B's depth is the clear value.
  const prime = new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, depthTest: true, depthWrite: true, depthFunc: THREE.AlwaysDepth,
    uniforms: {image: {value: null}, depthImage: {value: null}, nearFar: {value: new THREE.Vector2(0.3, 150000)}, reversedDepth: {value: reversed ? 1 : 0}},
    vertexShader: VERTEX,
    fragmentShader: `precision highp float; uniform sampler2D image; uniform highp sampler2D depthImage; uniform vec2 nearFar; uniform float reversedDepth;
in vec2 vUv; out vec4 color;
${DEPTH_TOLERANCE_GLSL}
void main() {
  color = texture(image, vUv);
  float r = texture(depthImage, vUv).r, n = nearFar.x, f = nearFar.y;
  bool rev = reversedDepth > 0.5;
  if (rev ? r <= 0.0 : r >= 0.9999999) { gl_FragDepth = rev ? 0.0 : 1.0; return; }
  float z = rev ? n * f / (r * (f - n) + n) : 2.0 * n * f / ((f + n) - (r * 2.0 - 1.0) * (f - n));
  z += depthTolerance(z, nearFar, reversedDepth);
  gl_FragDepth = clamp(rev ? (n * f / z - n) / (f - n) : ((f + n) - 2.0 * n * f / z) / (f - n) * 0.5 + 0.5, 0.0, 1.0);
}`});
  plain.name = 'anax-plain'; // named for traces and the browser check
  prime.name = 'anax-prime';
  const screenScene = new THREE.Scene();
  screenScene.add(show);
  const screenCamera = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, 1); // the passes ignore it; a reversed-depth renderer calls its updateProjectionMatrix

  // One-pixel depth readback: a full-screen draw of one texel of the depth texture into a 1 x 1 float target. Where the water pass drew, the nearer of
  // the opaque depth and the water's (the larger value with reversed depth, else the smaller).
  const peek = new THREE.Mesh(FULL_SCREEN, new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, depthTest: false, depthWrite: false,
    uniforms: {depthImage: {value: null}, waterImage: {value: null}, water: {value: 0}, reversedDepth: {value: reversed ? 1 : 0}, texel: {value: new THREE.Vector2()}},
    vertexShader: VERTEX,
    fragmentShader: 'precision highp float; uniform highp sampler2D depthImage; uniform highp sampler2D waterImage; uniform float water; uniform float reversedDepth;' +
      'uniform vec2 texel; in vec2 vUv; out vec4 color;' +
      'void main() { float d = texelFetch(depthImage, ivec2(texel), 0).r;' +
      ' if (water > 0.5) { float w = texelFetch(waterImage, ivec2(texel), 0).r; d = reversedDepth > 0.5 ? max(d, w) : min(d, w); }' +
      ' color = vec4(d, 0.0, 0.0, 1.0); }'}));
  peek.frustumCulled = false;
  peek.material.name = 'anax-peek';
  const peekScene = new THREE.Scene();
  peekScene.add(peek);
  const peekTarget = floatTargets ? new THREE.WebGLRenderTarget(1, 1, {type: THREE.FloatType, depthBuffer: false, colorSpace: THREE.NoColorSpace,
    minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter}) : null;
  const peekBuffer = new Float32Array(4);

  const eye = new THREE.Vector3(), matrix = new THREE.Matrix4(), right = new THREE.Vector3(), up = new THREE.Vector3(), back = new THREE.Vector3();
  let planes = [camera.near, camera.far], drawnPlanes = null, drawnVersion = -1, version = 0, waterDrawn = false;

  /** Put the camera where the orbit view says (the grid frame shifted by the engine's origin) and give it this view's clip planes. */
  function setView(view) {
    const axes = basis(view), at = cameraPosition(view);
    camera.position.set(at[0] - origin.x, at[1] - origin.y, at[2]);
    matrix.makeBasis(right.set(...axes.right), up.set(...axes.up), back.set(-axes.forward[0], -axes.forward[1], -axes.forward[2]));
    camera.quaternion.setFromRotationMatrix(matrix);
    planes = nearFar(view.range);
    camera.near = planes[0];
    camera.far = planes[1];
    camera.updateProjectionMatrix();
    camera.updateMatrixWorld(true);
    version++;
  }

  /**
   * Draw the scene into the target and show it on the canvas (ADR 0073). 1. The opaque pass: camera layer 0 into target A.
   * 2. With `water` (the water pass): A's colour copied into B and A's depth, pushed back by the water's tolerance, into B's depth (`prime`),
   * then the camera's `water.layer` drawn into B over it; the water's materials read A's colour and depth (`water.bind(target)`). 3. `pass` is a full-screen material (the haze and sky) that reads the
   * colour (B, or A without water) as `colorTexture`, A's depth as `depthTexture` and, if it has the uniform, B's depth as `waterDepthTexture`, and draws
   * the canvas; without one the colour is shown as it is. 4. `overlay` ({scene, bind}, the region bounds) is drawn onto the canvas after that. A is cleared to the background at alpha 0 and every opaque
   * material writes alpha 1 (no alpha to coverage: the plants' leaves are cut at their mask), so A's resolved alpha is the share
   * of a pixel's samples the opaque pass covered: the ocean shows through the uncovered share of a silhouette instead of
   * the background the resolve blended in (the coast's bright dotted line).
   */
  function render(pass = null, water = null, overlay = null) {
    renderer.setRenderTarget(target);
    renderer.setClearColor(background, 0);
    renderer.clear(true, true, true);
    camera.layers.set(0);
    camera.layers.enable(SHELF_LAYER);
    renderer.render(scene, camera);
    camera.layers.disable(SHELF_LAYER);
    let colour = target.texture;
    waterDrawn = Boolean(water);
    if (water) {
      water.bind(target);
      renderer.setRenderTarget(waterTarget);
      prime.uniforms.image.value = target.texture;
      prime.uniforms.depthImage.value = target.depthTexture;
      prime.uniforms.nearFar.value.set(...planes);
      show.material = prime;
      renderer.render(screenScene, screenCamera);
      camera.layers.set(water.layer);
      renderer.render(scene, camera);
      camera.layers.set(0);
      colour = waterTarget.texture;
    }
    renderer.setRenderTarget(null);
    if (pass) {
      pass.uniforms.colorTexture.value = colour;
      pass.uniforms.depthTexture.value = target.depthTexture;
      if (pass.uniforms.waterDepthTexture) pass.uniforms.waterDepthTexture.value = water ? waterTarget.depthTexture : null;
      show.material = pass;
    } else {
      plain.uniforms.image.value = colour;
      show.material = plain;
    }
    renderer.render(screenScene, screenCamera);
    if (overlay) {
      // 4. The overlay: scene geometry drawn on the canvas after the haze, so it is not fogged, tinted or refracted. It reads the nearer of the
      // opaque and the water depth (B's depth, which the prime step made at least A's) to hide what lies behind, and writes no depth.
      overlay.bind({depth: water ? waterTarget.depthTexture : target.depthTexture, planes, reversed});
      renderer.render(overlay.scene, camera);
    }
    drawnPlanes = planes;
    drawnVersion = version;
  }

  /** The programs of the engine's own passes, as entries for view3d-programs.js: every frame's (the copy to the canvas and the depth pick), or the water pass's start. */
  const programEntries = water => (water ? [{key: 'prime', material: prime, mesh: show}] : [{key: 'plain', material: plain, mesh: show}, {key: 'peek', material: peek.material, mesh: peek}]);

  /** True when the depth texture belongs to the camera as it is now (it has not moved since the last draw). */
  const depthIsCurrent = () => drawnVersion === version;

  /**
   * The grid point the last frame drew at a screen point (CSS pixels from the canvas corner), or null: nothing was drawn there (the far plane),
   * the depth is stale, or the browser cannot read float targets. The caller redraws first when the camera has moved.
   */
  function pickGround(px, py) {
    if (!peekTarget || !depthIsCurrent()) return null;
    renderer.getDrawingBufferSize(size);
    const cssWidth = renderer.domElement.clientWidth, cssHeight = renderer.domElement.clientHeight;
    const x = Math.min(size.x - 1, Math.max(0, Math.floor(px * size.x / cssWidth))), y = Math.min(size.y - 1, Math.max(0, Math.floor((cssHeight - py) * size.y / cssHeight)));
    peek.material.uniforms.depthImage.value = target.depthTexture;
    peek.material.uniforms.waterImage.value = waterDrawn ? waterTarget.depthTexture : target.depthTexture;
    peek.material.uniforms.water.value = waterDrawn ? 1 : 0;
    peek.material.uniforms.texel.value.set(x, y);
    renderer.setRenderTarget(peekTarget);
    renderer.render(peekScene, screenCamera);
    renderer.readRenderTargetPixels(peekTarget, 0, 0, 1, 1, peekBuffer);
    renderer.setRenderTarget(null);
    const value = peekBuffer[0];
    if (!(reversed ? value > 0 : value < 1)) return null; // the far plane: the clear value
    // Unproject with the matrix the depth was drawn with (the projection holds the reversed mapping when it is on).
    const point = new THREE.Vector3(2 * px / cssWidth - 1, 1 - 2 * py / cssHeight, reversed ? value : 2 * value - 1).unproject(camera);
    return [point.x + origin.x, point.y + origin.y, point.z];
  }

  /** The distance along the view axis of a depth-texture value, for the passes that read it. */
  const linearDepth = value => viewDepth(value, drawnPlanes?.[0] ?? planes[0], drawnPlanes?.[1] ?? planes[1], reversed);

  /**
   * The last frame's opaque coverage (A's resolved alpha) over drawing-buffer pixels [x0, y0, x1, y1) (y up; default the whole buffer), read back
   * (slow; for checks): {pixels, empty (alpha 0), full (alpha 1), partial}. Where the scene covers every sample of a pixel, its alpha is 1.
   */
  function readCoverage(rect = null) {
    renderer.getDrawingBufferSize(size);
    const [x0, y0, x1, y1] = rect ?? [0, 0, size.x, size.y];
    const left = Math.max(0, Math.floor(x0)), bottom = Math.max(0, Math.floor(y0)), right = Math.min(size.x, Math.ceil(x1)), top = Math.min(size.y, Math.ceil(y1));
    const counts = {pixels: 0, empty: 0, full: 0, partial: 0};
    if (!(right > left && top > bottom)) return counts;
    const data = new Uint8Array((right - left) * (top - bottom) * 4);
    renderer.readRenderTargetPixels(target, left, bottom, right - left, top - bottom, data);
    for (let k = 3; k < data.length; k += 4) {
      counts.pixels++;
      if (data[k] === 0) counts.empty++;
      else if (data[k] === 255) counts.full++;
      else counts.partial++;
    }
    return counts;
  }

  /**
   * The last frame's region water fragments as B's alpha marks them while a caustic tier is drawn (253 with a bed hit, 254 without), read
   * back over the whole drawing buffer (slow; for checks): {water, bed}. Both 0 where the water pass did not draw.
   */
  function readWaterMarks() {
    const counts = {water: 0, bed: 0};
    if (!waterDrawn || !waterTarget) return counts;
    renderer.getDrawingBufferSize(size);
    const data = new Uint8Array(size.x * size.y * 4);
    renderer.readRenderTargetPixels(waterTarget, 0, 0, size.x, size.y, data);
    for (let k = 3; k < data.length; k += 4) {
      if (data[k] === 253) { counts.water++; counts.bed++; } else if (data[k] === 254) counts.water++;
    }
    return counts;
  }

  resize();
  return {
    THREE, renderer, scene, camera, resize, setView, render, programEntries, pickGround, linearDepth, depthIsCurrent, reversed, readCoverage, readWaterMarks,
    get target() { return target; },
    get waterTarget() { return waterTarget; },
    get planes() { return planes; },
    get origin() { return origin; },
    set origin(next) { origin = next; },
    /** The clear colour as bytes (the sky's horizon colour while the haze pass is on), or null for the page's own flat colour. */
    set background(rgb) { background = rgb ? new THREE.Color(rgb[0] / 255, rgb[1] / 255, rgb[2] / 255) : new THREE.Color(DEFAULT_BACKGROUND); },
    /** The colour target A is cleared to, as the shaders read it back (0..1). */
    get clearColour() { return [background.r, background.g, background.b]; },
    /** Where the grid point (x, y, z) is in the engine's world. */
    gridToWorld: (x, y, z = 0) => new THREE.Vector3(x - origin.x, y - origin.y, z),
    get size() { renderer.getDrawingBufferSize(size); return size.clone(); },
    get floatPicking() { return Boolean(peekTarget); },
    gl: renderer.getContext(),
  };
}
