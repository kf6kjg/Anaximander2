// Region labels on the 3D page (ADR 0073 amended): a small floating tag over each region, in the manner of a
// viewer's avatar name tags, designed here from that description (no viewer code or art was read or copied). One DOM element per region: a rounded,
// translucent dark box with light text and a short pointer, placed above the region's highest point and projected every frame so it keeps one CSS size
// whatever the distance. The layout (which tags show, where, how faintly) is pure arithmetic in `layoutLabels`, so Node can test it.
//
// Compositing. The tags are screen-space DOM above the canvas and below the page's controls: they are never part of the scene, so the haze, the water
// and the refraction cannot touch them. Structures and water do not hide them (as name tags show through); terrain does (a tag whose anchor
// is behind a hill or ridge nearer the camera is hidden, view3d-occlusion.js), and so do distance, the screen's edge and other tags. A tag fades in and
// out over 150 ms (view3d.css), so a ridge's edge does not make it flicker.
import {regionLabelLines} from './labels.js';
import {createOcclusion} from './view3d-occlusion.js';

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

/** A tag's rectangle and opacity, or `{reason}` ('behind', 'far' or 'off-screen') when it cannot show whatever else is on the screen. */
function tagBox(tag, {width, height}) {
  if (tag.x === null) return {reason: 'behind'};
  const opacity = labelOpacity(tag.distance);
  if (opacity <= 0) return {reason: 'far'};
  const left = tag.x - tag.width / 2, top = tag.y - POINTER - tag.height, right = left + tag.width, bottom = top + tag.height;
  if (right < 0 || bottom < 0 || left > width || top > height) return {reason: 'off-screen'};
  return {left, top, right, bottom, opacity};
}

/**
 * Which tags show. `tags` is [{key, x, y, depth, distance, width, height, occluded}]: the anchor's screen point (CSS pixels) and distance from the camera,
 * null `x` for a point behind the camera, the tag's own size, and `occluded` for a tag whose anchor terrain hides. A tag is placed centred over
 * its anchor with its bottom edge `POINTER` above it. Tags go nearest first; one is hidden when it is behind the camera, beyond FADE_END, entirely off the
 * canvas (`width` x `height`), occluded, or overlapping (within GAP) a tag already placed; an occluded tag is not placed, so it blocks no other. At most
 * MAX_LABELS are placed. Returns `{shown: [{key, left, top, opacity}], hidden: [{key, reason}]}` with reason one of 'behind', 'far', 'off-screen',
 * 'occluded', 'overlap', 'limit'.
 */
export function layoutLabels(tags, {width, height}) {
  const shown = [], hidden = [], placed = [];
  for (const tag of [...tags].sort((a, b) => (a.distance ?? Infinity) - (b.distance ?? Infinity) || (a.key < b.key ? -1 : 1))) {
    const box = tagBox(tag, {width, height});
    if (box.reason) { hidden.push({key: tag.key, reason: box.reason}); continue; }
    const {left, top, right, bottom, opacity} = box;
    if (tag.occluded) { hidden.push({key: tag.key, reason: 'occluded'}); continue; }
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
 *
 * Terrain occlusion: `update(project, {sight, stamp})` takes `sight(anchor)`, the clearance of the line from the eye to an anchor above the
 * terrain in metres (view3d-occlusion.js; negative: hidden by terrain; null: unknown) and `stamp()`, a value that changes when the view or the tiles do.
 * Only tags that could otherwise show are tested, and each verdict is kept until the stamp changes and 100 ms have passed. `pending` is true while a
 * verdict is stale, so the page draws once more to refresh it. With no `sight` (or with the labels off) nothing is tested.
 */
export function createLabels({container, size, now = undefined}) {
  const elements = new Map();  // key -> {element, name, detail, text, width, height, applied}
  let candidates = [], selected = null, requested = true, last = {shown: [], hidden: []}, candidatesVersion = 0, pending = false;
  const occlusion = createOcclusion({now});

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
    get pending() { return requested && pending; },
    setRequested(on) { requested = Boolean(on); sync(); if (!requested) { last = {shown: [], hidden: []}; occlusion.clear(); pending = false; } },
    setRegions(next) { candidates = next; candidatesVersion++; sync(); },
    refresh: sync,
    setSelected(key) {
      selected = key;
      for (const [id, entry] of elements) entry.element.classList.toggle('selected', id === key);
    },
    /** The last layout: what showed and what was hidden and why. */
    get state() {
      return {requested, candidates: candidates.length, shown: last.shown.map(s => ({...s})), hidden: last.hidden.map(h => ({...h})), clearances: occlusion.clearances};
    },
    update(project, {sight = null, stamp = () => 0} = {}) {
      if (!requested) return last;
      const canvas = size();
      const tags = candidates.map(({region, anchor}) => {
        const key = `${region.x},${region.y}`, entry = elements.get(key), at = project(anchor);
        return {key, anchor, x: at ? at.x : null, y: at ? at.y : null, depth: at?.depth ?? null, distance: at?.distance ?? Infinity, width: entry.width, height: entry.height, occluded: false};
      });
      // Only a tag that could show at all is tested: not one behind the camera, beyond the fade or off the canvas.
      const verdicts = sight ? occlusion.update(tags.filter(tag => !tagBox(tag, canvas).reason), {stamp: `${stamp()}|${candidatesVersion}`, sight}) : null;
      pending = Boolean(verdicts?.pending);
      if (verdicts) for (const tag of tags) tag.occluded = verdicts.occluded.has(tag.key);
      last = layoutLabels(tags, canvas);
      const shownKeys = new Map(last.shown.map(s => [s.key, s]));
      for (const [key, entry] of elements) {
        const place = shownKeys.get(key);
        const next = place ? `${place.left.toFixed(1)},${place.top.toFixed(1)},${place.opacity.toFixed(3)}` : null;
        if (next === entry.applied) continue;
        entry.applied = next;
        entry.element.classList.toggle('shown', Boolean(place));
        // A hidden tag's opacity goes to 0 and `.shown` leaves, which view3d.css delays by the 150 ms fade, so it fades out where it stood.
        if (place) {
          entry.element.style.transform = `translate(${place.left.toFixed(1)}px, ${place.top.toFixed(1)}px)`;
          entry.element.style.opacity = place.opacity.toFixed(3);
        } else entry.element.style.opacity = '0';
      }
      for (const {key, reason} of last.hidden) { const entry = elements.get(key); if (entry) entry.element.dataset.hidden = reason; }
      for (const {key} of last.shown) { const entry = elements.get(key); if (entry) delete entry.element.dataset.hidden; }
      return last;
    },
    dispose() { for (const entry of elements.values()) entry.element.remove(); elements.clear(); },
  };
}
