// Region labels on the 3D page (ADR 0073 amended): a small floating tag over each region, in the manner of a
// viewer's avatar name tags, designed here from that description (no viewer code or art was read or copied). One DOM element per region: a rounded,
// translucent dark box with light text and a short pointer, placed above the region's highest point and projected every frame so it keeps one CSS size
// whatever the distance. The layout (which tags show, where, how faintly) is pure arithmetic in `layoutLabels`, so Node can test it.
//
// Compositing. The tags are screen-space DOM above the canvas and below the page's controls: they are never part of the scene, so the haze, the water
// and the refraction cannot touch them; terrain does not hide them (as name tags show through). Only distance, the screen's edge and other tags do.
import {regionLabelLines} from './labels.js';

export const MAX_LABELS = 64;        // tags in the DOM at once (the regions nearest the pivot are candidates)
export const LIFT = 12;              // metres above the region's highest point the tag's pointer touches
export const FADE_START = 1500;      // metres from the camera: a tag is fully opaque up to here ...
export const FADE_END = 3000;        // ... fades out linearly, and is gone from here
export const GAP = 4;                // pixels kept clear around a placed tag; another tag nearer than this is hidden
export const POINTER = 6;            // pixels from the tag's bottom edge to the anchor (the pointer's height)

/** A tag's opacity at `distance` metres from the camera: 1 up to FADE_START, 0 from FADE_END, linear between. */
export function labelOpacity(distance) {
  if (!(distance < FADE_END)) return 0;
  return distance <= FADE_START ? 1 : (FADE_END - distance) / (FADE_END - FADE_START);
}

/**
 * Which tags show. `tags` is [{key, x, y, depth, distance, width, height}]: the anchor's screen point (CSS pixels) and distance from the camera, null
 * `x` for a point behind the camera, and the tag's own size. A tag is placed centred over its anchor with its bottom edge `POINTER` above it. Tags go
 * nearest first; one is hidden when it is behind the camera, beyond FADE_END, entirely off the canvas (`width` x `height`), or overlapping (within GAP) a tag
 * already placed. At most MAX_LABELS are placed. Returns `{shown: [{key, left, top, opacity}], hidden: [{key, reason}]}` with reason one of
 * 'behind', 'far', 'off-screen', 'overlap', 'limit'.
 */
export function layoutLabels(tags, {width, height}) {
  const shown = [], hidden = [], placed = [];
  for (const tag of [...tags].sort((a, b) => (a.distance ?? Infinity) - (b.distance ?? Infinity) || (a.key < b.key ? -1 : 1))) {
    if (tag.x === null) { hidden.push({key: tag.key, reason: 'behind'}); continue; }
    const opacity = labelOpacity(tag.distance);
    if (opacity <= 0) { hidden.push({key: tag.key, reason: 'far'}); continue; }
    const left = tag.x - tag.width / 2, top = tag.y - POINTER - tag.height, right = left + tag.width, bottom = top + tag.height;
    if (right < 0 || bottom < 0 || left > width || top > height) { hidden.push({key: tag.key, reason: 'off-screen'}); continue; }
    if (placed.some(p => left < p.right + GAP && right > p.left - GAP && top < p.bottom + GAP && bottom > p.top - GAP)) { hidden.push({key: tag.key, reason: 'overlap'}); continue; }
    if (shown.length >= MAX_LABELS) { hidden.push({key: tag.key, reason: 'limit'}); continue; }
    placed.push({left, top, right, bottom});
    shown.push({key: tag.key, left, top, opacity});
  }
  return {shown, hidden};
}

/**
 * The controller over a container element. `setRegions([{region, anchor: [x, y, z]}])` gives the candidates (the page picks the regions nearest the
 * pivot and each one's anchor in grid metres), `setSelected(key)` marks the destination's tag, `update(project)` lays the tags out for the frame
 * (`project(point)` gives `{x, y, depth, distance}` or null) and writes them to the DOM; `refresh()` re-reads the regions' text (names, users, rating and
 * online state change with the poll). Elements are kept per region key and reused, so a steady view writes only what moved.
 */
export function createLabels({container, size}) {
  const elements = new Map();  // key -> {element, name, detail, text, width, height, applied}
  let candidates = [], selected = null, requested = true, last = {shown: [], hidden: []};

  function build(key) {
    const element = document.createElement('div');
    element.className = 'region-tag';
    element.dataset.key = key;
    const name = document.createElement('strong'), detail = document.createElement('small');
    element.append(name, detail);
    container.append(element);
    const entry = {element, name, detail, text: '', width: 0, height: 0, applied: null};
    elements.set(key, entry);
    return entry;
  }

  // The text of a region's tag; measured only when it changes, since measuring forces a layout.
  function describe(entry, region) {
    const lines = regionLabelLines(region);
    const text = `${lines[0]}\n${lines[2]} · ${lines[1]}`;
    entry.element.classList.toggle('offline', region.online === false);
    if (text === entry.text) return;
    entry.text = text;
    entry.name.textContent = lines[0];
    entry.detail.textContent = `${lines[2]} · ${lines[1]}`;
    const box = entry.element.getBoundingClientRect();
    entry.width = box.width || 120;
    entry.height = box.height || 36;
  }

  function sync() {
    const keys = new Set();
    for (const {region} of candidates) {
      const key = `${region.x},${region.y}`;
      keys.add(key);
      const entry = elements.get(key) ?? build(key);
      entry.element.hidden = !requested;
      // Hidden, a tag forgets its last placement, so the first layout after the switch comes back on shows it even if the camera has not moved.
      if (!requested) { entry.element.classList.remove('shown'); entry.applied = null; }
      entry.element.classList.toggle('selected', key === selected);
      describe(entry, region);
    }
    for (const [key, entry] of elements) {
      if (keys.has(key)) continue;
      entry.element.remove();
      elements.delete(key);
    }
  }

  return {
    get requested() { return requested; },
    setRequested(on) { requested = Boolean(on); sync(); if (!requested) last = {shown: [], hidden: []}; },
    setRegions(next) { candidates = next; sync(); },
    refresh: sync,
    setSelected(key) {
      selected = key;
      for (const [id, entry] of elements) entry.element.classList.toggle('selected', id === key);
    },
    /** The last layout: what showed and what was hidden and why. */
    get state() { return {requested, candidates: candidates.length, shown: last.shown.map(s => ({...s})), hidden: last.hidden.map(h => ({...h}))}; },
    update(project) {
      if (!requested) return last;
      const tags = candidates.map(({region, anchor}) => {
        const key = `${region.x},${region.y}`, entry = elements.get(key), at = project(anchor);
        return {key, x: at ? at.x : null, y: at ? at.y : null, depth: at?.depth ?? null, distance: at?.distance ?? Infinity, width: entry.width, height: entry.height};
      });
      last = layoutLabels(tags, size());
      const shownKeys = new Map(last.shown.map(s => [s.key, s]));
      for (const [key, entry] of elements) {
        const place = shownKeys.get(key);
        const next = place ? `${place.left.toFixed(1)},${place.top.toFixed(1)},${place.opacity.toFixed(3)}` : null;
        if (next === entry.applied) continue;
        entry.applied = next;
        entry.element.classList.toggle('shown', Boolean(place));
        if (place) {
          entry.element.style.transform = `translate(${place.left.toFixed(1)}px, ${place.top.toFixed(1)}px)`;
          entry.element.style.opacity = place.opacity.toFixed(3);
        }
      }
      for (const {key, reason} of last.hidden) { const entry = elements.get(key); if (entry) entry.element.dataset.hidden = reason; }
      for (const {key} of last.shown) { const entry = elements.get(key); if (entry) delete entry.element.dataset.hidden; }
      return last;
    },
    dispose() { for (const entry of elements.values()) entry.element.remove(); elements.clear(); },
  };
}
