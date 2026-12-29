// Per-plane passes (ADR 0076 amended): the opaque scene drawn again for each horizontal plane in view, clipped at it, into a target of
// its own with a depth texture. The water pass reads the scene under each water plane from its target (the refraction source): nothing standing
// above the water can then be met by the bent ray or hide what lies under it, so the march needs no rejection and no fallback for it (the owner's
// object-shaped distortions that crawled with the camera). The reflection mirror (view3d-reflect.js) keeps the other side of the same planes for its
// reflections: `keep` is 'below' or 'above', and the plane list, the cap and the target pool are shared logic. With `mirror` each plane is drawn by a
// camera at the eye reflected about it (`mirrorAxes` of view3d-reflect.js: the eye's axes reflected, right reversed, so the scene is drawn as it is and
// faces are culled as usual), into a colour target read with linear filtering and cleared to black at alpha 0 (its alpha is what the mirror covers).
//
// At most MAX_PLANES planes get a source in a frame, the nearest first; a plane beyond the cap bends nothing (the unbent ray). A plane's share of the
// bend eases in and out over PLANE_EASE_MS as it gains or loses its source, so the change is smooth; a plane that has just come into view starts at
// its share at once (it was not on the screen to change). The logic (`choosePlanes`, `easeShares`) is engine-free for Node tests.
import {SIDE_MIRROR_LAYER} from './view3d-ocean-sides.js';

/** The most planes given a clipped source in a frame. */
export const MAX_PLANES = 4;
/** The source's size as a share of the drawing buffer (the owner allows less than full size; full size keeps the bed as sharp as A). */
export const PLANE_SCALE = 1;
/** How long a plane's share of the bend takes to ease from 0 to 1 or back (milliseconds). */
export const PLANE_EASE_MS = 400;
/** Heights within this many metres are one plane. */
export const PLANE_SNAP = 0.01;

/** The key of the plane at a height (metres). */
export const planeKey = height => Math.round(height / PLANE_SNAP);

/**
 * The planes to draw this frame. `candidates` [{key, height, distance}] are the planes in view (one entry per key: the nearest distance from the
 * camera to water at that height); `shares` the shares last frame (Map key -> 0..1). The nearest `cap` planes are wanted; a plane that is not wanted
 * but still holds a share keeps its source while it eases out, up to `cap` more. Returns {wanted: Set of keys, drawn: [{key, height}] (wanted first,
 * nearest first)}.
 */
export function choosePlanes(candidates, shares, cap = MAX_PLANES) {
  const byDistance = [...candidates].sort((a, b) => a.distance - b.distance || a.key - b.key);
  const wanted = new Set(byDistance.slice(0, cap).map(c => c.key));
  const drawn = byDistance.filter(c => wanted.has(c.key));
  const fading = byDistance.filter(c => !wanted.has(c.key) && (shares.get(c.key) ?? 0) > 0).slice(0, cap);
  // A pane plane keeps its axis, coordinate and facing; the distance is the ranking's only.
  return {wanted, drawn: [...drawn, ...fading].map(({distance, ...plane}) => plane)};
}

/**
 * The shares after `dt` milliseconds: a wanted plane rises toward 1 and any other plane in view falls toward 0, by dt / PLANE_EASE_MS; a plane new to
 * the view starts at 1 when wanted, else 0; planes out of view are forgotten. `inView` holds the candidates' keys. Returns {shares (a new Map), easing
 * (true while any plane in view is between 0 and 1)}.
 */
export function easeShares(shares, wanted, inView, dt, ease = PLANE_EASE_MS) {
  const next = new Map(), step = ease > 0 ? Math.max(dt, 0) / ease : 1;
  let easing = false;
  for (const key of inView) {
    const was = shares.get(key);
    const share = was === undefined ? (wanted.has(key) ? 1 : 0) : wanted.has(key) ? Math.min(1, was + step) : Math.max(0, was - step);
    next.set(key, share);
    if (share > 0 && share < 1) easing = true;
  }
  return {shares: next, easing};
}

/** How far a vertical pane's mirror keeps from its plane (m), so the wall under the pane, in the same plane, is not reflected in it. */
export const PANE_CLIP = 0.05;

/**
 * The clipping planes of a plane pass's plane p, in the engine's world (the grid less `origin` in x and y), as {normal, constant}: a point x is kept
 * where dot(normal, x) + constant >= 0. A water plane keeps the side `keep` names; a vertical pane plane the side it faces, PANE_CLIP off
 * it, and over the drawn ocean (`floor`, its height, or null) also only what lies above the ocean: the ocean is drawn by its own pass, which no mirror
 * draws, so what it hides (the region walls hanging under it, a bed below it) would show in a pane's mirror as dark slabs. The horizontal mirrors
 * keep what is above their water already.
 */
export function clipPlanes(p, {keep, origin, floor = null}) {
  if (p.axis === undefined) return [{normal: [0, 0, keep === 'below' ? -1 : 1], constant: keep === 'below' ? p.height : -p.height}];
  const c = p.coord - (p.axis === 0 ? origin.x : origin.y);
  const side = {normal: [p.axis === 0 ? p.outward : 0, p.axis === 1 ? p.outward : 0, 0], constant: -(p.outward * c + PANE_CLIP)};
  return Number.isFinite(floor) ? [side, {normal: [0, 0, 1], constant: -floor}] : [side];
}

/**
 * The passes' controller. `engine` is view3d-engine.js's; `keep` 'below' (the refraction source) or 'above' (the reflection mirror); `mirror` draws each plane
 * from the eye reflected about it; `onClip(plane)` is called with the clipping plane (a THREE.Plane in the engine's world, kept where its distance
 * is positive) before each plane's draw and `onClip(null)` after the last, for materials that clip themselves (the skirts' shader). `frame(candidates,
 * now)` draws the planes for this frame; `sourceFor(height)` gives {texture, depthTexture, share, height} for a plane drawn this frame, else null.
 * `setQuality({cap, scale})` changes the cap and the targets' size; `release()` frees every target.
 *
 * A candidate may instead be a vertical pane plane {key, axis, coord, outward} (view3d-reflect.js; grid metres), mirrored about x = coord
 * (axis 0) or y = coord (axis 1) and kept on the side it faces, PANE_CLIP away from it. With `slots` above 1 the planes drawn share one target, side
 * by side, each in a slot of the buffer's size (scaled); `sourceFor(key)` then also gives the plane's `slot`, and `slots` how many the target holds.
 * `floor()` gives the drawn ocean's height (or null): a vertical plane's mirror also keeps only what lies above it, and `onClip(plane, under)` gets that
 * second plane (null when there is none).
 */
export function createPlanePasses({THREE, engine, keep = 'below', mirror = false, onClip = () => {}, cap = MAX_PLANES, scale = PLANE_SCALE, slots = 1,
  floor = () => null}) {
  const {renderer, scene, camera} = engine;
  const pool = [], used = new Map(), heights = new Map(), size = new THREE.Vector2(), clear = new THREE.Color();
  let shares = new Map(), last = null, easing = false, width = 0, height = 0;
  const plane = new THREE.Plane(new THREE.Vector3(0, 0, keep === 'below' ? -1 : 1), 0), under = new THREE.Plane(new THREE.Vector3(0, 0, 1), 0);
  // The mirror's camera, made at its first use; `basis` its rotation.
  let mirrorCamera = null;
  const basis = mirror ? new THREE.Matrix4() : null, axis = mirror ? [new THREE.Vector3(), new THREE.Vector3(), new THREE.Vector3()] : null;
  const filter = mirror ? THREE.LinearFilter : THREE.NearestFilter;
  // Shared slots: one target for every plane, `slotOf` each drawn plane's slot this frame.
  let shared = null;
  const slotOf = new Map(), planesOf = new Map();

  function makeTarget(across = 1) {
    const depthTexture = new THREE.DepthTexture(width * across, height, engine.reversed ? THREE.FloatType : THREE.UnsignedIntType);
    depthTexture.minFilter = depthTexture.magFilter = THREE.NearestFilter;
    return new THREE.WebGLRenderTarget(width * across, height, {depthTexture, minFilter: filter, magFilter: filter, colorSpace: THREE.NoColorSpace});
  }
  /**
   * The camera that draws plane p: the eye's own, or (mirror) the eye reflected about the plane z = p.height (the engine's z is the grid's), or about
   * the vertical plane across p.axis at p.coord (the engine's x and y are the grid's less its origin).
   */
  function cameraFor(p) {
    if (!mirror) return camera;
    mirrorCamera ??= new THREE.PerspectiveCamera();
    mirrorCamera.layers.set(0);
    mirrorCamera.layers.enable(SIDE_MIRROR_LAYER); // the ocean's sides over pits, as the flat deep colour: the water pass that draws them itself reads the mirror
    mirrorCamera.fov = camera.fov;
    mirrorCamera.aspect = camera.aspect;
    mirrorCamera.near = camera.near;
    mirrorCamera.far = camera.far;
    mirrorCamera.updateProjectionMatrix();
    camera.updateMatrixWorld();
    const e = camera.matrixWorld.elements, across = p.axis ?? 2;
    // The eye's axes reflected (F reverses the component across the plane), right reversed so the camera stays a rotation.
    const f = (v, k) => (k === across ? -v : v);
    axis[0].set(-f(e[0], 0), -f(e[1], 1), -f(e[2], 2));
    axis[1].set(f(e[4], 0), f(e[5], 1), f(e[6], 2));
    axis[2].set(f(e[8], 0), f(e[9], 1), f(e[10], 2));
    basis.makeBasis(...axis);
    mirrorCamera.quaternion.setFromRotationMatrix(basis);
    const at = [e[12], e[13], e[14]], c = across === 2 ? p.height : p.coord - (across === 0 ? engine.origin.x : engine.origin.y);
    at[across] = 2 * c - at[across];
    mirrorCamera.position.set(...at);
    mirrorCamera.updateMatrixWorld(true);
    return mirrorCamera;
  }
  /** The THREE.Planes of clipPlanes for plane p (reused from draw to draw). */
  function clipsFor(p) {
    const clips = clipPlanes(p, {keep, origin: engine.origin, floor: floor()});
    clips.forEach(({normal, constant}, i) => { (i ? under : plane).normal.set(...normal); (i ? under : plane).constant = constant; });
    return clips.length > 1 ? [plane, under] : [plane];
  }
  function release(target) { target.depthTexture?.dispose(); target.dispose(); }
  function releaseAll() {
    for (const target of [...pool, ...used.values()]) release(target);
    if (shared) release(shared);
    shared = null; pool.length = 0; used.clear(); heights.clear(); slotOf.clear(); planesOf.clear();
  }
  function resize() {
    renderer.getDrawingBufferSize(size);
    const w = Math.max(1, Math.round(size.x * scale)), h = Math.max(1, Math.round(size.y * scale));
    if (w === width && h === height) return;
    width = w; height = h;
    releaseAll();
  }

  return {
    keep,
    get easing() { return easing; },
    get count() { return slots > 1 ? slotOf.size : used.size; },
    get shares() { return new Map(shares); },
    get scale() { return scale; },
    get cap() { return cap; },
    get slots() { return slots; },
    /** The targets alive (in use or pooled). */
    get targets() { return pool.length + used.size + (shared ? 1 : 0); },
    setQuality(next) {
      if (Number.isInteger(next.cap) && next.cap >= 0) cap = next.cap;
      if (next.scale > 0) scale = next.scale;
    },
    /** Free every target and forget the shares (the reflection `off` tier: GL memory back to what it was). */
    release() { releaseAll(); shares = new Map(); last = null; easing = false; },
    frame(candidates, now = performance.now()) {
      resize();
      const {wanted, drawn} = choosePlanes(candidates, shares, cap);
      const eased = easeShares(shares, wanted, candidates.map(c => c.key), last === null ? 0 : now - last);
      shares = eased.shares;
      easing = eased.easing;
      last = now;
      // Targets follow the planes drawn: a plane keeps its target from frame to frame, a plane gone returns its target to the pool.
      const keys = new Set(drawn.filter(p => (shares.get(p.key) ?? 0) > 0).map(p => p.key));
      for (const [key, target] of used) if (!keys.has(key)) { used.delete(key); pool.push(target); }
      slotOf.clear();
      planesOf.clear();
      const layers = camera.layers.mask;
      camera.layers.set(0);
      renderer.setClearColor(mirror ? clear.setRGB(0, 0, 0) : clear.setRGB(...engine.clearColour), 0);
      if (slots > 1 && keys.size) {
        // One target for every plane, cleared whole, each plane drawn into its own slot.
        shared ??= makeTarget(slots);
        shared.viewport.set(0, 0, width * slots, height);
        shared.scissorTest = false;
        renderer.setRenderTarget(shared);
        renderer.clear(true, true, true);
      }
      for (const p of drawn) {
        if (!keys.has(p.key)) continue;
        let target;
        if (slots > 1) {
          const slot = slotOf.size;
          if (slot >= slots) continue;
          slotOf.set(p.key, slot);
          target = shared;
          target.viewport.set(slot * width, 0, width, height);
          target.scissor.set(slot * width, 0, width, height);
          target.scissorTest = true;
        } else {
          target = used.get(p.key);
          if (!target) { target = pool.pop() ?? makeTarget(); used.set(p.key, target); }
        }
        // The engine's world is the grid shifted in x and y only, so a plane at grid height h is z = h there.
        if (p.axis === undefined) heights.set(p.key, p.height);
        planesOf.set(p.key, p);
        const clips = clipsFor(p);
        onClip(...clips);
        renderer.clippingPlanes = clips;
        renderer.setRenderTarget(target);
        if (slots <= 1) renderer.clear(true, true, true);
        renderer.render(scene, cameraFor(p));
      }
      if (shared) shared.scissorTest = false;
      renderer.clippingPlanes = [];
      onClip(null);
      camera.layers.mask = layers;
      renderer.setRenderTarget(null);
    },
    sourceFor(h) {
      const key = planeKey(h), target = used.get(key);
      return target ? {texture: target.texture, depthTexture: target.depthTexture, share: shares.get(key) ?? 0, height: heights.get(key) ?? h} : null;
    },
    /** The plane drawn this frame under `key`, with its share and (shared slots) its slot in the one target; else null. */
    sourceForKey(key) {
      const plane = planesOf.get(key);
      if (!plane) return null;
      const target = slots > 1 ? shared : used.get(key);
      return target ? {texture: target.texture, depthTexture: target.depthTexture, share: shares.get(key) ?? 0, slot: slotOf.get(key) ?? 0, plane} : null;
    },
    /**
     * The mirror cameras of the planes drawn this frame, for the tile renderer (a tile one of them sees is loaded and shown): `into(i)`
     * gives the i-th camera to copy into (the caller's own, kept from frame to frame); returns [{camera, width, height}], the picture's size in CSS
     * pixels (the main camera's resolution times the scale). The copy's projection is made again with its own depth convention: the renderer turns the
     * mirror camera's projection to reversed depth when it draws, a flag `copy` does not carry, and the tile renderer builds the camera's frustum by
     * that flag (with the projection reversed and the flag not, it culls every tile the mirror alone sees).
     */
    mirrorViews(into, cssSize) {
      if (!mirror) return [];
      return [...planesOf.values()].map((p, i) => {
        const view = into(i).copy(cameraFor(p));
        view.updateProjectionMatrix();
        return {camera: view, width: Math.max(1, Math.round(cssSize.x * scale)), height: Math.max(1, Math.round(cssSize.y * scale))};
      });
    },
    /** The planes drawn this frame, with their slots: [{key, slot, share, plane}]. */
    get drawnPlanes() { return [...planesOf.entries()].map(([key, plane]) => ({key, slot: slotOf.get(key) ?? 0, share: shares.get(key) ?? 0, plane})); },
    dispose() { releaseAll(); },
  };
}
