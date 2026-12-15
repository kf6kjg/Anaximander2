// The 3D page's hook for camera presets. It uses only the extension point of
// ADR 0059 (`window.anax3d` and the `anax3d:ready` event): /3d?preset=NAME or /3d?camera=... moves the camera once the first tileset is
// shown, and holds the viewer's vertical field of view whatever the canvas shape. Read-only: nothing is fetched or written, and the
// parameters are parsed strictly by view3d-presets.js.
import {findPreset, frustumFov, presetFromSearch, presetNames, viewForPreset} from './view3d-presets.js';

const RAD = Math.PI / 180;
let wantedFovy = null;

function enforceFov(scene) {
  if (wantedFovy === null) return;
  const frustum = scene.camera.frustum;
  const fov = frustumFov(wantedFovy, frustum.aspectRatio);
  if (Math.abs(frustum.fov - fov) > 1e-9) frustum.fov = fov;
}

function apply(spec) {
  const api = window.anax3d;
  if (!api?.getView() || !spec) return false;
  wantedFovy = spec.fov * RAD;
  enforceFov(api.scene);
  api.setView(viewForPreset(spec));
  document.body.dataset.preset = spec.name;
  api.scene.requestRender();
  return true;
}

function start() {
  const api = window.anax3d;
  api.scene.preRender.addEventListener(enforceFov);
  window.anax3dPresets = Object.freeze({names: presetNames, find: findPreset, apply: spec => apply(typeof spec === 'string' ? findPreset(spec) : spec)});
  const requested = presetFromSearch(location.search);
  if (requested.error) {
    console.warn(requested.error);
    document.body.dataset.preset = 'invalid';
    return;
  }
  if (!requested.preset) return;
  const go = () => apply(requested.preset);
  if (api.getView()) go(); else window.addEventListener('anax3d:ready', go, {once: true});
}

if (window.anax3d) start(); // without CesiumJS the page has no anax3d (ADR 0059) and there is nothing to place
