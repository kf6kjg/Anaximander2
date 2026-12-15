const viewers = [{path: '/', name: 'Leaflet'}, {path: '/classic', name: 'Classic World Map'}, {path: '/3d', name: '3D'}];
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

export function viewFragment(view, target) {
  if (!view) return '';
  const params = new URLSearchParams({x: view.x.toFixed(4), y: view.y.toFixed(4), zoom: view.zoom.toFixed(6)});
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
  const fields = params.get('destination')?.split(',').map(number);
  if (fields?.length !== 5) return {view: {x, y, zoom}, target: null};
  const [gridX, gridY, localX, localY, z] = fields;
  const target = {x: gridX, y: gridY, localX, localY, z};
  const valid = [gridX, gridY].every(value => Number.isInteger(value) && value >= 0 && value <= MAX_GRID);
  return {view: {x, y, zoom}, target: valid && validLocal(target) ? target : null};
}

export function viewerNavigation(nav, current) {
  const links = [];
  for (const viewer of viewers) {
    const link = document.createElement('a');
    link.textContent = viewer.name;
    link.href = viewer.path;
    if (current === viewer.path) link.setAttribute('aria-current', 'page');
    nav.append(link);
    links.push({link, path: viewer.path});
  }
  return (view, target) => {
    const fragment = viewFragment(view, target);
    for (const {link, path} of links) link.href = path + fragment;
  };
}
