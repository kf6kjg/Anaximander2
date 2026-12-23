import {viewerPaths} from './site.js';

// The launcher's routes, or a static snapshot's file names (site.js, ADR 0089). `key` is how a page names itself to viewerNavigation.
const viewers = [{key: '/', path: viewerPaths.leaflet, name: 'Leaflet'}, {key: '/classic', path: viewerPaths.classic, name: 'Classic World Map'},
  {key: '/3d', path: viewerPaths['3d'], name: '3D'}];
const MAX_GRID = 16777215;
const GRID_EDGE = (MAX_GRID + 1) * 256;

export function validLocal({localX, localY, z}) {
  return [localX, localY, z].every(Number.isInteger) &&
    localX >= 0 && localX < 256 && localY >= 0 && localY < 256 && z >= 0 && z <= 10000;
}

export function worldDestination(target) {
  if (!target) return null;
  return {x: target.x * 256 + target.localX, y: target.y * 256 + target.localY};
}

export function handoff(region, target, {sample, gridAuthority}) {
  if (sample) return {reason: 'The sample map has no grid destination.'};
  if (!region?.name?.trim()) return {reason: 'This region has no known name.'};
  if (region.online === false) return {reason: 'This region is offline.'};
  if (!gridAuthority) return {reason: 'Set the grid login URL to open destinations.'};
  if (!validLocal(target)) return {reason: 'Enter valid local coordinates.'};
  const name = encodeURIComponent(region.name).replace(/[!'()*]/g,
    character => '%' + character.charCodeAt(0).toString(16).toUpperCase());
  return {url: `hop://${gridAuthority}/${name}/${target.localX}/${target.localY}/${target.z}`};
}

const DEGREES = 180 / Math.PI;
// The 3D page's own fragment also carries its camera's pose (ADR 0076 amended): the pivot's height `z` (m) and the `heading` and `pitch`
// (degrees), so a reload or a shared link restores the view. A view without all three (every 2D viewer's, and the links between viewers) writes none.
const POSE_LIMIT = 1e6;

export function viewFragment(view, target) {
  if (!view) return '';
  const params = new URLSearchParams({x: view.x.toFixed(4), y: view.y.toFixed(4), zoom: view.zoom.toFixed(6)});
  if ([view.z, view.heading, view.pitch].every(Number.isFinite)) {
    params.set('z', view.z.toFixed(2));
    params.set('heading', (view.heading * DEGREES).toFixed(3));
    params.set('pitch', (view.pitch * DEGREES).toFixed(3));
  }
  if (target) params.set('destination', [target.x, target.y, target.localX, target.localY, target.z].join(','));
  return '#' + params;
}

export function readViewFragment(hash) {
  const params = new URLSearchParams(hash.replace(/^#/, ''));
  function number(value) { return value?.trim() ? Number(value) : NaN; }
  const [x, y, zoom] = ['x', 'y', 'zoom'].map(key => number(params.get(key)));
  // The camera can sit over ocean outside the unsigned grid. The catalog's
  // padded extent is checked before restoring this view.
  if (![x, y, zoom].every(Number.isFinite) || x < -GRID_EDGE || y < -GRID_EDGE || x > 2 * GRID_EDGE || y > 2 * GRID_EDGE ||
      zoom < -10 || zoom > 5) return null;
  const view = {x, y, zoom};
  // The pose, when all three are there and in range (the pitch from straight down to level; the 3D page keeps it within its own limits).
  const [z, heading, pitch] = ['z', 'heading', 'pitch'].map(key => number(params.get(key)));
  if ([z, heading, pitch].every(Number.isFinite) && Math.abs(z) <= POSE_LIMIT && Math.abs(heading) <= 36000 && pitch >= -90 && pitch <= 0) {
    const turn = 2 * Math.PI, h = heading / DEGREES;
    Object.assign(view, {z, heading: ((h % turn) + turn) % turn, pitch: pitch / DEGREES});
  }
  const fields = params.get('destination')?.split(',').map(number);
  if (fields?.length !== 5) return {view, target: null};
  const [gridX, gridY, localX, localY, tz] = fields;
  const target = {x: gridX, y: gridY, localX, localY, z: tz};
  const valid = [gridX, gridY].every(value => Number.isInteger(value) && value >= 0 && value <= MAX_GRID);
  return {view, target: valid && validLocal(target) ? target : null};
}

export function viewerNavigation(nav, current) {
  const links = [];
  for (const viewer of viewers) {
    const link = document.createElement('a');
    link.textContent = viewer.name;
    link.href = viewer.path;
    if (current === viewer.key) link.setAttribute('aria-current', 'page');
    nav.append(link);
    links.push({link, path: viewer.path});
  }
  return (view, target) => {
    const fragment = viewFragment(view, target);
    for (const {link, path} of links) link.href = path + fragment;
  };
}

/** Regions at most this many apart (in x and in y) are one group: a group of islands is, a test corner of the grid a thousand regions away is not. */
export const GROUP_GAP = 16;

/**
 * The largest group of `regions` ({x, y} region numbers), which the maps show first: with two far corners in use, the box round everything is almost all
 * empty ocean. Groups of equal size: the one whose first region is the most south-western (by x, then y). Regions with one position count once.
 */
export function mainGroup(regions, gap = GROUP_GAP) {
  const cells = new Map(), left = new Map(), cellOf = v => Math.floor(v / gap);
  for (const region of [...regions].sort((a, b) => a.x - b.x || a.y - b.y)) {
    const key = `${region.x},${region.y}`;
    if (left.has(key)) continue;
    left.set(key, region);
    const cell = `${cellOf(region.x)},${cellOf(region.y)}`;
    if (!cells.has(cell)) cells.set(cell, new Set());
    cells.get(cell).add(key);
  }
  const take = (key, region) => { left.delete(key); cells.get(`${cellOf(region.x)},${cellOf(region.y)}`).delete(key); };
  let best = [];
  for (const [key, region] of left) { // deleting while a Map is walked is defined: what is gone is not visited
    take(key, region);
    const group = [region];
    for (let i = 0; i < group.length; i++) {
      const {x, y} = group[i];
      for (let cx = cellOf(x) - 1; cx <= cellOf(x) + 1; cx++) {
        for (let cy = cellOf(y) - 1; cy <= cellOf(y) + 1; cy++) {
          for (const near of [...cells.get(`${cx},${cy}`) ?? []]) {
            const other = left.get(near);
            if (Math.abs(other.x - x) > gap || Math.abs(other.y - y) > gap) continue;
            take(near, other);
            group.push(other);
          }
        }
      }
    }
    if (group.length > best.length) best = group;
  }
  return best;
}
