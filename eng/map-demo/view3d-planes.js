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
  return {wanted, drawn: [...drawn, ...fading].map(({key, height}) => ({key, height}))};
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

/**
 * The passes' controller. `engine` is view3d-engine.js's; `keep` 'below' (the refraction source) or 'above' (the reflection mirror); `mirror` draws each plane
 * from the eye reflected about it; `onClip(height, keep)` is called before each plane's draw and `onClip(null)` after the last, for materials that
 * clip themselves (the skirts' shader). `frame(candidates, now)` draws the planes for this frame; `sourceFor(height)` gives {texture, depthTexture, share,
 * height} for a plane drawn this frame, else null. `setQuality({cap, scale})` changes the cap and the targets' size; `release()` frees every target.
 */
export function createPlanePasses({THREE, engine, keep = 'below', mirror = false, onClip = () => {}, cap = MAX_PLANES, scale = PLANE_SCALE}) {
  const {renderer, scene, camera} = engine;
  const pool = [], used = new Map(), heights = new Map(), size = new THREE.Vector2(), clear = new THREE.Color();
  let shares = new Map(), last = null, easing = false, width = 0, height = 0;
  const plane = new THREE.Plane(new THREE.Vector3(0, 0, keep === 'below' ? -1 : 1), 0);
  // The mirror's camera, made at its first use; `basis` its rotation.
  let mirrorCamera = null;
  const basis = mirror ? new THREE.Matrix4() : null, axis = mirror ? [new THREE.Vector3(), new THREE.Vector3(), new THREE.Vector3()] : null;
  const filter = mirror ? THREE.LinearFilter : THREE.NearestFilter;

  function makeTarget() {
    const depthTexture = new THREE.DepthTexture(width, height, engine.reversed ? THREE.FloatType : THREE.UnsignedIntType);
    depthTexture.minFilter = depthTexture.magFilter = THREE.NearestFilter;
    return new THREE.WebGLRenderTarget(width, height, {depthTexture, minFilter: filter, magFilter: filter, colorSpace: THREE.NoColorSpace});
  }
  /** The camera that draws the plane at height h: the eye's own, or (mirror) the eye reflected about the plane z = h (the engine's z is the grid's). */
  function cameraFor(h) {
    if (!mirror) return camera;
    mirrorCamera ??= new THREE.PerspectiveCamera();
    mirrorCamera.layers.set(0);
    mirrorCamera.fov = camera.fov;
    mirrorCamera.aspect = camera.aspect;
    mirrorCamera.near = camera.near;
    mirrorCamera.far = camera.far;
    mirrorCamera.updateProjectionMatrix();
    camera.updateMatrixWorld();
    const e = camera.matrixWorld.elements;
    axis[0].set(-e[0], -e[1], e[2]);
    axis[1].set(e[4], e[5], -e[6]);
    axis[2].set(e[8], e[9], -e[10]);
    basis.makeBasis(...axis);
    mirrorCamera.quaternion.setFromRotationMatrix(basis);
    mirrorCamera.position.set(e[12], e[13], 2 * h - e[14]);
    mirrorCamera.updateMatrixWorld(true);
    return mirrorCamera;
  }
  function release(target) { target.depthTexture?.dispose(); target.dispose(); }
  function releaseAll() { for (const target of [...pool, ...used.values()]) release(target); pool.length = 0; used.clear(); heights.clear(); }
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
    get count() { return used.size; },
    get shares() { return new Map(shares); },
    get scale() { return scale; },
    get cap() { return cap; },
    /** The targets alive (in use or pooled). */
    get targets() { return pool.length + used.size; },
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
      const layers = camera.layers.mask;
      camera.layers.set(0);
      for (const p of drawn) {
        if (!keys.has(p.key)) continue;
        let target = used.get(p.key);
        if (!target) { target = pool.pop() ?? makeTarget(); used.set(p.key, target); }
        // The engine's world is the grid shifted in x and y only, so a plane at grid height h is z = h there.
        plane.constant = keep === 'below' ? p.height : -p.height;
        heights.set(p.key, p.height);
        onClip(p.height, keep);
        renderer.clippingPlanes = [plane];
        renderer.setRenderTarget(target);
        renderer.setClearColor(mirror ? clear.setRGB(0, 0, 0) : clear.setRGB(...engine.clearColour), 0);
        renderer.clear(true, true, true);
        renderer.render(scene, cameraFor(p.height));
      }
      renderer.clippingPlanes = [];
      onClip(null, keep);
      camera.layers.mask = layers;
      renderer.setRenderTarget(null);
    },
    sourceFor(h) {
      const key = planeKey(h), target = used.get(key);
      return target ? {texture: target.texture, depthTexture: target.depthTexture, share: shares.get(key) ?? 0, height: heights.get(key) ?? h} : null;
    },
    dispose() { releaseAll(); },
  };
}
