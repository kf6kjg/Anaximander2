// The 3D page's frame-time readout (docs/map-demo.md "Frame statistics"). Behind `/3d?stats` and loaded only then (view3d-app.js imports it
// after the page), so a page without the parameter fetches, parses and runs none of this and the page's own frame loop has no hook for it. It reads
// what `window.anax3d` already reports: the page's frame counter (`stats.frames`, one per drawn frame), the reflection tier, the tiles loaded and
// the GL memory counts. The page draws only while something changes, so the readout holds its last numbers while the page is idle and measures
// again as soon as it draws.

/** How many drawn frames the median covers (`?stats=N` overrides, 2 to 600). */
export const DEFAULT_WINDOW = 60;
/** The readout's own refresh period, which is not a frame cost: text is rewritten twice a second. */
export const REFRESH_MS = 500;

export function windowSize(search) {
  const raw = new URLSearchParams(search).get('stats');
  const n = raw === null || raw === '' ? DEFAULT_WINDOW : Math.floor(Number(raw));
  return Number.isFinite(n) ? Math.min(600, Math.max(2, n)) : DEFAULT_WINDOW;
}

/** The median of the numbers (the upper middle of an even count, as `anax3d.bench` takes it), or null for none. */
export function median(values) {
  if (!values.length) return null;
  const sorted = [...values].sort((a, b) => a - b);
  return sorted[sorted.length >> 1];
}

/**
 * Turns the page's frame counter, sampled once per animation frame, into the intervals between drawn frames that follow one another. An interval is
 * counted only when the previous animation frame drew too, so an idle spell, a tab in the background or a gesture's first frame never counts as a
 * slow frame. The last `size` intervals are kept.
 */
export function createFrameWindow(size = DEFAULT_WINDOW) {
  const intervals = [];
  let counter = null, lastDrawn = null;
  return {
    /** Feed one animation frame: its time (ms) and the page's drawn-frame counter. */
    sample(now, frames) {
      const drew = counter !== null && frames > counter;
      counter = frames;
      if (!drew) { lastDrawn = null; return; }
      if (lastDrawn !== null) {
        intervals.push(now - lastDrawn);
        if (intervals.length > size) intervals.shift();
      }
      lastDrawn = now;
    },
    get count() { return intervals.length; },
    get median() { return median(intervals); },
    get max() { return intervals.length ? Math.max(...intervals) : null; },
    reset() { intervals.length = 0; counter = null; lastDrawn = null; },
  };
}

const MB = 1048576;

/** The readout's lines from the numbers (kept apart from the DOM so a test can read them). */
export function readoutLines({median: ms, count, tier, loaded, failed, textures, geometries, heapBytes}) {
  return [
    ms === null ? `frame: waiting for ${count < 1 ? 'drawn frames' : 'more frames'}` : `frame: ${ms.toFixed(1)} ms median (${(1000 / ms).toFixed(0)} fps), last ${count}`,
    `reflections: ${tier}`,
    `tiles: ${loaded} loaded${failed ? `, ${failed} failed` : ''}`,
    `GL: ${textures} textures, ${geometries} geometries` + (heapBytes === null ? '' : `; JS heap ${(heapBytes / MB).toFixed(0)} MB`),
  ];
}

/** Adds the overlay to `container` and starts measuring; returns a function that removes it. */
export function createStatsOverlay({anax3d, container, search, requestFrame = requestAnimationFrame, cancelFrame = cancelAnimationFrame}) {
  const frames = createFrameWindow(windowSize(search));
  const box = container.ownerDocument.createElement('pre');
  box.className = 'stats-overlay';
  box.setAttribute('aria-hidden', 'true');
  container.append(box);
  let handle = 0, shown = 0;
  const tick = now => {
    handle = requestFrame(tick);
    frames.sample(now, anax3d.stats.frames);
    if (now - shown < REFRESH_MS) return;
    shown = now;
    const info = anax3d.renderer.info.memory, s = anax3d.stats;
    const ms = frames.median;
    box.textContent = readoutLines({median: ms, count: frames.count, tier: anax3d.reflections.tier, loaded: s.loaded, failed: s.failed,
      textures: info.textures, geometries: info.geometries, heapBytes: globalThis.performance?.memory?.usedJSHeapSize ?? null}).join('\n');
    const data = container.ownerDocument.body.dataset;
    data.statsMedian = ms === null ? '' : ms.toFixed(2);
    data.statsFrames = String(frames.count);
  };
  handle = requestFrame(tick);
  return () => { cancelFrame(handle); box.remove(); };
}
