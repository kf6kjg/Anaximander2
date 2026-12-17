// The 3D page's hook for camera presets. It uses only the extension point
// (`window.anax3d` and the `anax3d:ready` event): /3d?preset=NAME or /3d?camera=... moves the camera once the first tileset is shown, and
// holds the viewer's vertical field of view whatever the canvas shape (three's field of view is the vertical one). Read-only: nothing is fetched
// or written, and the parameters are parsed strictly by view3d-presets.js.
import {findPreset, presetFromSearch, presetNames, viewForPreset} from './view3d-presets.js';

function apply(spec) {
  const api = window.anax3d;
  if (!api?.getView() || !spec) return false;
  api.setFov(spec.fov);
  api.setView(viewForPreset(spec));
  document.body.dataset.preset = spec.name;
  return true;
}

function start() {
  window.anax3dPresets = Object.freeze({names: presetNames, find: findPreset, apply: spec => apply(typeof spec === 'string' ? findPreset(spec) : spec)});
  const requested = presetFromSearch(location.search);
  if (requested.error) {
    console.warn(requested.error);
    document.body.dataset.preset = 'invalid';
    return;
  }
  if (!requested.preset) return;
  const go = () => apply(requested.preset);
  if (window.anax3d.getView()) go(); else window.addEventListener('anax3d:ready', go, {once: true});
}

if (window.anax3d) start(); // without a WebGL context the page has no anax3d and there is nothing to place
