// The 3D page's tile memory budget (ADR 0073, amendment of 2026-12-21): how much a view's tiles may take (`chooseBudget`), the detail that fits it
// (`detailStep`) and the renderer held to it (`fitToBudget`, which view3d-tiles.js uses). No engine is imported, so Node tests it, against the library's own core.
//
// 3DTilesRendererJS replaces a tile by its children only once all of them are in, and refuses new tiles once its cache is full of tiles in use. A view that
// needs more than the cache holds therefore stops refining wherever the refused tiles happen to be; when one is a child of the root, which has no picture
// of its own, nothing is drawn at all. So the page never asks for more than fits. Each frame it works out which tiles the view wants at the usual detail
// and what they weigh (exactly for a tile seen before, from the others for one not yet seen), and while that is over the budget it asks for less detail
// everywhere: a rung of RUNGS, first a larger screen-space error, then a shallower tree. The last rung is the root's children alone, which cover the whole
// grid; those are loaded first and are never refused, whatever the budget.
//
// It neither flickers nor thrashes, because every tile's weight is remembered once seen (a tile's name carries its content's hash):
// - it coarsens only when the tiles wanted are certain not to fit (one not seen counts as the lightest seen), and then goes to the first rung expected to;
// - it refines once the camera has been still for SETTLE_MS and everything wanted is in, to a rung that may fit. One that turns out not to has taught the
//   page the weights that say so, and is not tried again;
// - it refines while the camera moves only when the finer rung is expected to take no more than MOVING_SHARE of the budget.

export const MIB = 2 ** 20;
/** The budget of a phone or tablet, and the least of any device: 3DTilesRendererJS's own cache limit, so every view that fitted before the budget still does. */
export const TOUCH_MIB = 409.6;
/** The budget of a desktop whose browser does not say how much memory it has (Firefox and Safari). */
export const DESKTOP_MIB = 1280;
/** A desktop that does say gets this share of its memory, up to DESKTOP_MAX_MIB. */
export const MEMORY_SHARE = 3 / 16, DESKTOP_MAX_MIB = 1536;
/** The range of `?tileBudget=` (MiB). */
export const PIN_MIN_MIB = 0.001, PIN_MAX_MIB = 16384;
/** The cache's hard limit over the budget: room for tiles arriving while ones no longer wanted leave. And the share below which unused tiles are kept. */
export const HARD_SHARE = 1.125, KEEP_SHARE = 0.75;
/** What a tile weighs before any has been seen (bytes): about the average of a mixed view. */
export const FIRST_GUESS = 16 * MIB;
/** How long the camera must have been still before the detail is raised (ms), and the share of the budget a finer rung may take while it moves. */
export const SETTLE_MS = 500, MOVING_SHARE = 0.7;

/**
 * The budget {bytes, source}: `pinned` is the text of `?tileBudget=` (MiB) or null, `touch` whether the main input is a finger (a phone or tablet, whose
 * browser ends a page that takes too much memory), `deviceMemory` the browser's `navigator.deviceMemory` (GiB, rounded and capped by the browser; undefined
 * where there is none).
 */
export function chooseBudget({pinned = null, touch = false, deviceMemory} = {}) {
  const asked = typeof pinned === 'string' && pinned.trim() !== '' ? Number(pinned) : NaN;
  if (Number.isFinite(asked) && asked > 0) return {bytes: Math.min(PIN_MAX_MIB, Math.max(PIN_MIN_MIB, asked)) * MIB, source: 'url'};
  if (touch) return {bytes: TOUCH_MIB * MIB, source: 'touch'};
  if (Number.isFinite(deviceMemory) && deviceMemory > 0) {
    return {bytes: Math.min(DESKTOP_MAX_MIB, Math.max(TOUCH_MIB, deviceMemory * 1024 * MEMORY_SHARE)) * MIB, source: 'memory'};
  }
  return {bytes: DESKTOP_MIB * MIB, source: 'desktop'};
}

/** The rungs, finest first: the screen-space error in steps of the square root of 2 from `base` to 64 times it, then a depth limit from 10 down to 2 levels. */
export function detailRungs(base) {
  const errors = Array.from({length: 13}, (_, k) => ({errorTarget: base * 2 ** (k / 2), maxDepth: Infinity}));
  const depths = Array.from({length: 9}, (_, k) => ({errorTarget: base * 64, maxDepth: 10 - k}));
  return [...errors, ...depths];
}

/** What the tiles seen so far weigh (bytes), by name, and what to expect of one not seen: `kind` is the number of its contents. */
export function tileWeights() {
  const known = new Map(), kinds = new Map();
  let least = Infinity, total = 0;
  return {
    get size() { return known.size; },
    learn(name, bytes, kind = 1) {
      if (known.has(name) || !(bytes > 0)) return;
      known.set(name, bytes);
      least = Math.min(least, bytes);
      total += bytes;
      const of = kinds.get(kind) ?? {count: 0, bytes: 0};
      kinds.set(kind, {count: of.count + 1, bytes: of.bytes + bytes});
    },
    /** At least this much: an unseen tile counts as the lightest seen. */
    atLeast: tile => known.get(tile.name) ?? (known.size ? least : 0),
    /** The best guess: an unseen tile counts as the average of its kind, or of all. */
    expected(tile) {
      const seen = known.get(tile.name), of = kinds.get(tile.kind);
      return seen ?? (of ? of.bytes / of.count : known.size ? total / known.size : FIRST_GUESS);
    },
  };
}

/**
 * The tiles the renderer wants at a rung: what 3DTilesRendererJS 0.5.5 marks used for REPLACE tiles (its `markUsedTiles` pass), so that the sum is exact.
 * A tile is {name, kind, error, depth, inView, loaded, children}, `children` null where it has none or they are not read yet, `name` null without content.
 * `wanted` are the tiles to have loaded: every tile in view down to the rung, and the siblings of each, since a tile gives way only to all its children
 * (`ancestors` false, `?load=lean`: the finest tiles in view alone). `kept` are tiles it holds on to if it has them, and never asks for.
 */
export function tilesAt(root, {errorTarget, maxDepth}, ancestors = true) {
  const wanted = [], kept = [];
  const want = tile => { if (tile.name !== null) wanted.push(tile); };
  const visit = tile => {
    if (!tile.inView) return false;
    if (!tile.children || tile.error <= errorTarget || tile.depth + 1 >= maxDepth) { want(tile); return true; }
    const seen = tile.children.map(visit);
    if (!seen.includes(true)) { kept.push(...tile.children.filter(child => child.name !== null)); return false; }
    if (ancestors) { want(tile); tile.children.forEach((child, i) => { if (!seen[i]) want(child); }); }
    return true;
  };
  visit(root);
  return {wanted, kept};
}

/** The state before any frame. `rung` null: chosen at the first step. */
export const detailState = () => ({rung: null, stillSince: -Infinity, settled: false});

/**
 * The state after a frame: `root` the view's tiles (above), `rungs` detailRungs, `budget` in bytes, `weights` tileWeights, `moving` whether the camera (or
 * the set of cameras) changed since the last frame. `settled` false asks for another frame: a finer rung may yet be tried.
 */
export function detailStep(state, {now, root, rungs, budget, weights, moving = false, ancestors = true}) {
  const last = rungs.length - 1;
  const at = new Map();
  const tiles = rung => { if (!at.has(rung)) at.set(rung, tilesAt(root, rungs[rung], ancestors)); return at.get(rung); };
  const weigh = (rung, weight) => {
    const {wanted, kept} = tiles(rung);
    return wanted.reduce((sum, tile) => sum + weight(tile), 0) + kept.reduce((sum, tile) => sum + (tile.loaded ? weight(tile) : 0), 0);
  };
  const firstExpected = from => { for (let rung = from; rung < last; rung++) if (weigh(rung, weights.expected) <= budget) return rung; return last; };
  const stillSince = moving ? now : state.stillSince;
  const enter = rung => ({rung, stillSince, settled: rung === 0});

  if (state.rung === null) return enter(firstExpected(0));
  if (state.rung < last && weigh(state.rung, weights.atLeast) > budget) return enter(firstExpected(state.rung + 1));
  if (state.rung === 0) return enter(0);
  const still = now - stillSince >= SETTLE_MS;
  if (still && !tiles(state.rung).wanted.every(tile => tile.loaded)) return {rung: state.rung, stillSince, settled: false};
  const [weight, share] = still ? [weights.atLeast, 1] : [weights.expected, MOVING_SHARE];
  for (let rung = state.rung - 1; rung >= 0; rung--) if (weigh(rung, weight) <= budget * share) return enter(rung);
  return {rung: state.rung, stillSince, settled: still};
}

/** The parent's error: what loading a tile removes from the picture, since a tile is drawn only once all its siblings are in too. */
const gain = tile => tile.parent?.traversal ? tile.parent.traversal.error : Infinity;

/**
 * The order tiles are fetched and decoded in, for 3DTilesRendererJS's queues (positive: `a` goes first). By what the picture gains, so the root's children
 * come first and a tile's children together, wherever they lie; its own order asks for a sibling outside the view last, and all the others wait for it.
 */
export function loadOrder(a, b) {
  const number = (x, y) => (x === y ? 0 : x > y ? 1 : -1);
  if ((a.priority ?? 0) !== (b.priority ?? 0)) return number(a.priority ?? 0, b.priority ?? 0);
  if (!a.traversal || !b.traversal) return 0;
  return number(Number(a.traversal.used), Number(b.traversal.used)) || number(gain(a), gain(b)) || number(b.internal.depth, a.internal.depth)
    || number(a.traversal.error, b.traversal.error) || number(b.traversal.distanceFromCamera, a.traversal.distanceFromCamera);
}

/**
 * What a model weighs, as 3DTilesRendererJS 0.5.5 counts it once it is loaded: every geometry and every picture once, a picture as the first texture that shows
 * it. `geometryBytes(geometry)` and `textureBytes(texture)` are the library's measures (view3d-tiles.js).
 */
export function modelBytes(root, {geometryBytes, textureBytes}) {
  const geometries = new Set(), textures = [], sources = new Set();
  let sum = 0;
  root.traverse(object => {
    if (object.geometry && !geometries.has(object.geometry)) { geometries.add(object.geometry); sum += Math.round(geometryBytes(object.geometry)); }
    if (object.material) for (const name in object.material) if (object.material[name]?.isTexture) textures.push(object.material[name]);
    textures.push(...(object.userData?.meshFeatures?.textures ?? []).filter(Boolean), ...(object.userData?.structuralMetadata?.textures ?? []).filter(Boolean));
  });
  for (const texture of textures) if (!sources.has(texture.source)) { sources.add(texture.source); sum += Math.round(textureBytes(texture)); }
  return sum;
}

/**
 * Holds a 3DTilesRendererJS TilesRenderer to a budget of `budget` bytes: call `update(now)` before each `tiles.update()`. `base` is the usual error target,
 * `ancestors` its `loadAncestors`, `weights` a tileWeights (one for all the page's tilesets). It reads the camera's view of the tiles as the renderer's own
 * pass is about to, and sets the error target, the depth limit and the cache's limits.
 */
export function fitToBudget(tiles, {budget, base, ancestors = true, weights = tileWeights()}) {
  const LOADED = 4, FAILED = -1; // tile.internal.loadingState
  const rungs = detailRungs(base), seen = {inView: false, error: Infinity, distanceFromCamera: Infinity};
  let state = detailState(), lastView = null;
  tiles.errorTarget = base;
  // A cache of its own for each tileset, not the library's one for all: while a changed index is being loaded, the tiles still on screen would otherwise
  // leave the new ones no room, and the page would change over to a tileset with holes.
  const cache = new tiles.lruCache.constructor();
  cache.unloadPriorityCallback = tiles.lruCache.unloadPriorityCallback;
  tiles.lruCache = cache;
  tiles.downloadQueue.priorityCallback = tiles.parseQueue.priorityCallback = loadOrder;
  // The root has no picture of its own, so stopping at it draws nothing: it always gives way to its children, however far the camera is.
  tiles.registerPlugin({name: 'ANAX_OPEN_ROOT', preprocessNode: tile => { if (!tile.parent && !tile.content && !tile.contents) tile.geometricError = Infinity; }});
  // A tile the cache throws away as it arrives fires only `dispose-model`: its weight is learnt there too, so it is not asked for again in vain.
  const kindOf = tile => 1 + (tile.internal.extraUris?.length ?? 0);
  // One dropped while it is still being read holds only a part of what it weighs (its terrain, not yet its structures), so nothing is learnt from it.
  const weighIn = ({tile}) => tile.internal.loadingState === LOADED && weights.learn(tile.content.uri, tiles.resourceTracker.getBytes(tile), kindOf(tile));
  tiles.addEventListener('load-model', weighIn);
  tiles.addEventListener('dispose-model', weighIn);

  const isIn = tile => tile.internal.loadingState === LOADED || tile.internal.loadingState === FAILED;
  function lookAt(tile) {
    tiles.ensureChildrenArePreprocessed(tile);
    tiles.calculateTileViewErrorWithPlugin(tile, seen);
    const {inView, error} = seen, below = tile.children;
    const open = inView && error > base && below.length > 0 && Boolean(below[below.length - 1].traversal);
    return {name: tile.internal.hasContent ? tile.content.uri : null, kind: kindOf(tile), error, depth: tile.internal.depth, inView, loaded: isIn(tile),
      children: open ? below.map(lookAt) : null};
  }
  const viewKey = () => tiles.cameras.map(camera => {
    const size = tiles.cameraMap.get(camera);
    return [...camera.matrixWorld.elements, ...camera.projectionMatrix.elements, size.x, size.y].join();
  }).join('|');

  const arriving = new WeakMap(); // a tile being read -> what its contents read so far weigh
  return {
    /**
     * A content of `tile` was read, weighs `bytes` (as the renderer will count it: `modelBytes`) and has nothing on the card yet. False: with it the tile is one
     * the cache will throw away as it arrives, so it goes now, before its pictures are uploaded (ADR 0095), and its weight is learnt.
     */
    arrive(tile, bytes) {
      const index = tile.internal.anaxContent ?? 0, sum = (index === 0 ? 0 : arriving.get(tile) ?? 0) + bytes;
      arriving.set(tile, sum);
      if (index < kindOf(tile) - 1 || tile.internal.bytesUsed > 0 || cache.cachedBytes + sum < cache.maxBytesSize) return true;
      weights.learn(tile.content.uri, sum, kindOf(tile));
      cache.remove(tile);
      return false;
    },
    update(now) {
      const root = tiles.root;
      if (!root) return;
      tiles.prepareForTraversal();
      const view = viewKey();
      state = detailStep(state, {now, root: lookAt(root), rungs, budget, weights, moving: view !== lastView, ancestors});
      lastView = view;
      const {errorTarget, maxDepth} = rungs[state.rung];
      tiles.errorTarget = errorTarget;
      tiles.maxDepth = maxDepth;
      // The root's children cover the grid: until they are in, and on the last rung (nothing but them), no tile is refused. Nor is one with `?load=lean`,
      // where a coarser tile may have to arrive before the finer ones it replaces can go.
      const covered = (root.internal.hasContent ? [root] : root.children).every(tile => !tile.internal?.hasContent || isIn(tile));
      cache.minBytesSize = budget * KEEP_SHARE;
      cache.maxBytesSize = covered && ancestors && state.rung < rungs.length - 1 ? budget * HARD_SHARE : Infinity;
    },
    /** Whether the detail is final for this view (false: update again, a finer rung may yet be tried). */
    get settled() { return state.settled; },
    /**
     * `detail` 'full', or 'reduced' while the view is drawn with less than the usual detail so that it fits; `errorTarget` and `maxDepth` (null: no limit)
     * the detail asked for; `tileBytes` what the tiles held weigh and `tileBudget` what a view's may.
     */
    get stats() {
      return {detail: state.rung > 0 ? 'reduced' : 'full', errorTarget: tiles.errorTarget, maxDepth: Number.isFinite(tiles.maxDepth) ? tiles.maxDepth : null,
        tileBytes: cache.cachedBytes, tileBudget: budget};
    },
  };
}
