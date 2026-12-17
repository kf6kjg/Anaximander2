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
import {nearFar, viewDepth} from './view3d-logic.js';

THREE.ColorManagement.enabled = false;

const FULL_SCREEN = new THREE.PlaneGeometry(2, 2);
const VERTEX = 'in vec3 position; in vec2 uv; out vec2 vUv; void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }';

export function createEngine({stage, depth = 'auto'}) {
  const renderer = new THREE.WebGLRenderer({antialias: false, powerPreference: 'high-performance', reversedDepthBuffer: depth !== 'standard'});
  renderer.outputColorSpace = THREE.LinearSRGBColorSpace;
  renderer.autoClear = false;
  renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
  const reversed = Boolean(renderer.capabilities.reversedDepthBuffer);
  const floatTargets = renderer.extensions.has('EXT_color_buffer_float');
  stage.append(renderer.domElement);
  const scene = new THREE.Scene();
  const camera = new THREE.PerspectiveCamera(60, 1, 0.3, 150000);
  camera.up.set(0, 0, 1);
  let origin = {x: 0, y: 0};
  const size = new THREE.Vector2();
  let target = null;
  const DEFAULT_BACKGROUND = 0x25484e;
  let background = new THREE.Color(DEFAULT_BACKGROUND);

  // The opaque pass draws into a 4x multisampled target with a depth texture, which is then shown on the canvas. Later passes (haze, water) read
  // this colour and depth.
  function makeTarget() {
    renderer.getDrawingBufferSize(size);
    target?.depthTexture?.dispose();
    target?.dispose();
    const depthTexture = new THREE.DepthTexture(size.x, size.y, reversed ? THREE.FloatType : THREE.UnsignedIntType);
    depthTexture.minFilter = depthTexture.magFilter = THREE.NearestFilter;
    target = new THREE.WebGLRenderTarget(size.x, size.y, {samples: 4, depthTexture, minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter,
      colorSpace: THREE.NoColorSpace});
  }
  function resize() {
    const width = Math.max(1, stage.clientWidth), height = Math.max(1, stage.clientHeight);
    renderer.setSize(width, height, false);
    camera.aspect = width / height;
    camera.updateProjectionMatrix();
    makeTarget();
  }

  const show = new THREE.Mesh(FULL_SCREEN, new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, depthTest: false, depthWrite: false,
    uniforms: {image: {value: null}}, vertexShader: VERTEX,
    fragmentShader: 'precision highp float; uniform sampler2D image; in vec2 vUv; out vec4 color; void main() { color = texture(image, vUv); }'}));
  show.frustumCulled = false;
  const plain = show.material;
  const screenScene = new THREE.Scene();
  screenScene.add(show);
  const screenCamera = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, 1); // the passes ignore it; a reversed-depth renderer calls its updateProjectionMatrix

  // One-pixel depth readback: a full-screen draw of one texel of the depth texture into a 1 x 1 float target.
  const peek = new THREE.Mesh(FULL_SCREEN, new THREE.RawShaderMaterial({glslVersion: THREE.GLSL3, depthTest: false, depthWrite: false,
    uniforms: {depthImage: {value: null}, texel: {value: new THREE.Vector2()}}, vertexShader: VERTEX,
    fragmentShader: 'precision highp float; uniform highp sampler2D depthImage; uniform vec2 texel; in vec2 vUv; out vec4 color;' +
      'void main() { color = vec4(texelFetch(depthImage, ivec2(texel), 0).r, 0.0, 0.0, 1.0); }'}));
  peek.frustumCulled = false;
  const peekScene = new THREE.Scene();
  peekScene.add(peek);
  const peekTarget = floatTargets ? new THREE.WebGLRenderTarget(1, 1, {type: THREE.FloatType, depthBuffer: false, colorSpace: THREE.NoColorSpace,
    minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter}) : null;
  const peekBuffer = new Float32Array(4);

  const eye = new THREE.Vector3(), matrix = new THREE.Matrix4(), right = new THREE.Vector3(), up = new THREE.Vector3(), back = new THREE.Vector3();
  let planes = [camera.near, camera.far], drawnPlanes = null, drawnVersion = -1, version = 0;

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
   * Draw the scene into the target and show it on the canvas. `pass` is a full-screen material (the haze and sky) that reads the target's
   * colour and depth as its `colorTexture` and `depthTexture` uniforms and draws the canvas; without one the target is shown as it is.
   */
  function render(pass = null) {
    renderer.setRenderTarget(target);
    renderer.setClearColor(background, 1);
    renderer.clear(true, true, true);
    renderer.render(scene, camera);
    renderer.setRenderTarget(null);
    if (pass) {
      pass.uniforms.colorTexture.value = target.texture;
      pass.uniforms.depthTexture.value = target.depthTexture;
      show.material = pass;
    } else {
      plain.uniforms.image.value = target.texture;
      show.material = plain;
    }
    renderer.render(screenScene, screenCamera);
    drawnPlanes = planes;
    drawnVersion = version;
  }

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

  resize();
  return {
    THREE, renderer, scene, camera, resize, setView, render, pickGround, linearDepth, depthIsCurrent, reversed,
    get target() { return target; },
    get planes() { return planes; },
    get origin() { return origin; },
    set origin(next) { origin = next; },
    /** The clear colour as bytes (the sky's horizon colour while the haze pass is on), or null for the page's own flat colour. */
    set background(rgb) { background = rgb ? new THREE.Color(rgb[0] / 255, rgb[1] / 255, rgb[2] / 255) : new THREE.Color(DEFAULT_BACKGROUND); },
    /** Where the grid point (x, y, z) is in the engine's world. */
    gridToWorld: (x, y, z = 0) => new THREE.Vector3(x - origin.x, y - origin.y, z),
    get size() { renderer.getDrawingBufferSize(size); return size.clone(); },
    get floatPicking() { return Boolean(peekTarget); },
    gl: renderer.getContext(),
  };
}
