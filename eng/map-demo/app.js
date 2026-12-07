import {gridPosition, nativeMaxZoom, tileKey} from './coordinates.js';
import {regionLabelLines} from './labels.js';
import {createRegionList} from './region-list.js';
import {handoff, readViewFragment, validLocal, viewerNavigation, worldDestination} from './destination.js';

const $ = id => document.getElementById(id);
const classic = location.pathname === '/classic';
document.body.classList.toggle('classic-demo', classic);
const updateLinks = viewerNavigation($('viewer-links'), classic ? '/classic' : '/');
if (classic) {
  $('zoom-slider-label').hidden = false;
  $('region-list-title').textContent = 'Search results';
  $('search').placeholder = 'Find a region name';
  document.querySelector('label[for="search"]').textContent = 'Find a region by name';
  $('activity-label').textContent = 'People';
  $('show-destination').textContent = 'Show selection';
  $('open-viewer').textContent = 'Teleport';
  document.title = 'Anaximander · Classic World Map';
}

const notice = message => { $('notice').textContent = message; $('notice').hidden = !message; };
const tileUrl = tile => `/tiles/${encodeURIComponent(tile.file)}`;
const regionKey = ({x, y}) => `${x},${y}`;
const regionBounds = ({x, y}) => ({west: x * 256, south: y * 256, east: (x + 1) * 256, north: (y + 1) * 256});
const supplied = readViewFragment(location.hash);
let data, extent, target, regionIndex = new Map(), searchIndex = [], classicQuery = '';
const regionList = createRegionList($('regions'), focusRegion, {classic});
let settings = {gridAuthority: null, live: null}, viewer, subscriber;
let minZoom = -10, maxZoom = 4, tilePixels = 256, loadGeneration = 0;
let missingImages = false, pollingSample = false;

function imageCache() {
  const images = new Map();
  return url => {
    if (images.has(url)) {
      const pending = images.get(url);
      images.delete(url);
      images.set(url, pending);
      return pending;
    }
    const pending = new Promise(resolve => {
      const image = new Image();
      image.decoding = 'async';
      image.onload = () => resolve(image);
      image.onerror = () => {
        if (images.get(url) === pending) images.delete(url);
        resolve(null);
      };
      image.src = url;
    });
    images.set(url, pending);
    while (images.size > 48) images.delete(images.keys().next().value);
    return pending;
  };
}

function oceanAverage(image) {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = 16;
  const ctx = canvas.getContext('2d', {willReadFrequently: true});
  ctx.imageSmoothingQuality = 'high';
  ctx.drawImage(image, 0, 0, 16, 16);
  const pixels = ctx.getImageData(0, 0, 16, 16).data;
  const sum = [0, 0, 0];
  for (let i = 0; i < pixels.length; i += 4) {
    for (let channel = 0; channel < 3; channel++) sum[channel] += pixels[i + channel];
  }
  return `rgb(${sum.map(value => Math.round(value / 256)).join(',')})`;
}

function showNotice() {
  if (!data) return;
  notice(missingImages ? 'Some tiles could not be loaded. Refresh to rescan the output and retry.' :
    data.metadataWarning || data.ringWarning ||
    (data.sample ? 'Synthetic sample map.' : !data.tiles.length ? 'No public tiles found. Check the map directory and filename format.' : ''));
}

function viewChanged() {
  const view = viewer?.getView();
  if (!view || !data) return;
  const zoom = Math.max(1, Math.min(8, 1 - Math.round(view.zoom)));
  $('tile-state').textContent = `${data.sample ? 'Sample' : 'Local'} tiles · Anax zoom ${zoom}`;
  const meterScale = 2 ** view.zoom;
  const meters = 100 / meterScale;
  const rounded = 10 ** Math.floor(Math.log10(meters));
  const distance = Math.floor(meters / rounded) * rounded;
  $('scale').style.width = `${distance * meterScale}px`;
  $('scale').textContent = distance >= 1000 ? `${distance / 1000} km` : `${distance} m`;
  $('zoom-in').disabled = view.zoom >= maxZoom;
  $('zoom-out').disabled = view.zoom <= minZoom;
  if (classic) {
    $('zoom-slider').min = viewer.minZoom();
    $('zoom-slider').value = view.zoom;
  }
  updateLinks(view, target);
  subscriber?.setViewport(view);
}

function updateAnnotations() {
  if (!data) return;
  viewer.setAnnotations({regions: data.regions, showGrid: !classic && $('grid-toggle').checked,
    showLabels: $('labels-toggle').checked, destination: worldDestination(target)});
}

function bindLayers() {
  let storage;
  try { storage = window.localStorage; } catch { /* Controls still work without storage. */ }
  const layers = (classic ? ['activity'] : ['grid', 'labels', 'activity']).map(name => ({
    key: `anaximander.demo.layer.${name}`,
    control: $(`${name}-toggle`),
  }));

  function sync(key = null) {
    if (!storage) return;
    for (const {key: savedKey, control} of layers) {
      if (key !== null && key !== savedKey) continue;
      try {
        const saved = storage.getItem(savedKey);
        control.checked = saved === 'true' || (saved !== 'false' && control.defaultChecked);
      } catch { /* Keep the current setting if storage cannot be read. */ }
    }
    updateAnnotations();
  }

  for (const {key, control} of layers) {
    control.addEventListener('change', () => {
      try { storage?.setItem(key, String(control.checked)); } catch { /* Keep the current page usable. */ }
      updateAnnotations();
    });
  }
  window.addEventListener('storage', event => {
    if (event.storageArea === storage && (event.key === null || layers.some(layer => layer.key === event.key))) {
      sync(event.key);
    }
  });
  window.addEventListener('pageshow', event => { if (event.persisted) sync(); });
  sync();
}

function destinationDetails() {
  const region = target && regionIndex.get(regionKey(target));
  $('selection').hidden = !region;
  if (!region) return;
  const lines = regionLabelLines(region);
  $('selection-title').textContent = lines[0];
  $('selection-detail').textContent = `${region.x}, ${region.y} · ${lines[1]}`;
  updateHandoff(region, destinationInputs());
}

function updateHandoff(region, local) {
  const result = handoff(region, local, {sample: data.sample, gridAuthority: settings.gridAuthority});
  const open = $('open-viewer');
  if (result.url) open.href = result.url;
  else open.removeAttribute('href');
  open.setAttribute('aria-disabled', String(!result.url));
  $('copy-location').disabled = !result.url;
  $('handoff-status').textContent = result.reason || '';
}

function setTarget(next) {
  target = next;
  if (target) {
    $('local-x').value = target.localX;
    $('local-y').value = target.localY;
    $('local-z').value = target.z;
  }
  destinationDetails();
  regionList.setSelected(target ? regionKey(target) : null);
  updateAnnotations();
  viewChanged();
}

function focusRegion(region, focus = true) {
  setTarget({x: region.x, y: region.y, localX: 128, localY: 128, z: 128});
  if (!focus) return;
  if (classic) viewer.setView({...worldDestination(target), zoom: viewer.getView().zoom});
  else viewer.fit(regionBounds(region), {maxZoom: 1});
}

function matchingRegions() {
  if (classic) return classicQuery ? searchIndex.filter(entry => entry.term.includes(classicQuery))
    .map(entry => entry.region) : [];
  const query = $('search').value.replace(/\s/g, '').toLowerCase();
  return query ? searchIndex.filter(entry => entry.term.includes(query)).map(entry => entry.region) : data.regions;
}

function renderRegions(reset = false) {
  const matches = matchingRegions();
  if (classic) $('region-count').textContent = matches.length.toLocaleString();
  regionList.setRegions(matches, classic && !classicQuery ? 'Find a region by name.' : data.regions.length ? 'No matching regions.' :
    'No base tiles found. Render map output, then refresh.', reset);
  return matches;
}

function mapExtent(catalog) {
  const entries = catalog.regions.length ? catalog.regions : catalog.tiles;
  if (!entries.length) return {west: 0, south: 0, east: 256, north: 256};
  const result = {west: Infinity, south: Infinity, east: -Infinity, north: -Infinity};
  for (const tile of entries) {
    const span = 256 * 2 ** (tile.z - 1);
    result.west = Math.min(result.west, tile.x * 256);
    result.south = Math.min(result.south, tile.y * 256);
    result.east = Math.max(result.east, tile.x * 256 + span);
    result.north = Math.max(result.north, tile.y * 256 + span);
  }
  return result;
}

function indexRegions() {
  regionIndex = new Map(data.regions.map(region => [regionKey(region), region]));
  if (classic) {
    searchIndex = data.regions.filter(region => region.name).map(region => ({region, term: region.name.toLowerCase()}));
    searchIndex.sort((a, b) => a.term.localeCompare(b.term));
  } else {
    searchIndex = data.regions.map(region => ({region,
      term: `${region.name || ''}${regionKey(region)}`.replace(/\s/g, '').toLowerCase()}));
  }
  $('region-count').textContent = data.regions.length.toLocaleString();
  renderRegions();
}

async function load() {
  $('refresh').disabled = true;
  const initial = !data;
  const shouldFit = initial || !data.tiles.length;
  loadGeneration++;
  try {
    const response = await fetch('/api/map', {cache: 'no-store'});
    if (!response.ok) throw new Error(`Map catalog returned HTTP ${response.status}`);
    const next = await response.json();
    const loadImage = imageCache();
    const firstBase = next.tiles.find(tile => tile.z === 1 && !tile.ring) || next.tiles.find(tile => tile.z === 1);
    const [ocean, tileImage] = await Promise.all([next.ocean ? loadImage(tileUrl({file: next.ocean})) : null,
      firstBase ? loadImage(tileUrl(firstBase)) : null]);
    const oceanColor = ocean ? oceanAverage(ocean) : '#25484e';
    tilePixels = tileImage ? tileImage.naturalWidth : 256;
    data = next;
    missingImages = Boolean((firstBase && !tileImage) || (next.ocean && !ocean));
    extent = mapExtent(data);
    maxZoom = classic ? 4 : nativeMaxZoom(tilePixels) + 2;
    $('zoom-slider').max = maxZoom;
    $('map-shell').style.backgroundColor = oceanColor;
    $('source').textContent = data.sample ? 'Built-in sample map' : 'Public map directory';
    $('source-badge').textContent = data.sample ? 'SYNTHETIC' : 'READ ONLY';
    $('map-title').textContent = data.title;
    $('map-subtitle').textContent = `${data.regions.length.toLocaleString()} regions · ${data.tiles.length.toLocaleString()} tiles${data.ringTiles ? ` (${data.ringTiles} ocean)` : ''} · ${tilePixels} px · north up`;
    indexRegions();
    viewer.setCatalog({data, index: new Map(data.tiles.map(tile => [tileKey(tile), tile])),
      ocean, oceanColor, tilePixels, extent, minZoom, maxZoom, loadImage});
    if (shouldFit) viewer.fit(extent, {maxZoom: 0});
    if (initial && supplied) {
      const {x, y, zoom} = supplied.view;
      const width = extent.east - extent.west, height = extent.north - extent.south;
      if (x >= extent.west - width && x <= extent.east + width &&
          y >= extent.south - height && y <= extent.north + height) {
        viewer.setView({x, y, zoom: Math.min(zoom, maxZoom)});
        target = supplied.target;
      }
    }
    setTarget(target && regionIndex.has(regionKey(target)) ? target : null);
    showNotice();
  } catch (error) {
    notice(`Could not load map output. ${error.message}. Use Refresh to try again.`);
    $('tile-state').textContent = 'Map unavailable';
    if (initial) $('source').textContent = 'Connection unavailable';
  } finally {
    $('refresh').disabled = false;
  }
}

function pointInfo(x, y) {
  const point = gridPosition({lat: y, lng: x});
  const here = regionIndex.get(regionKey(point));
  $('position').textContent = `${here?.name ? here.name + ' · ' : ''}Grid ${point.x}, ${point.y} / Local ${point.localX}, ${point.localY} m`;
  return point;
}

function choosePoint(x, y) {
  const point = pointInfo(x, y);
  setTarget(regionIndex.has(regionKey(point)) ? {...point, z: target?.z ?? 128} : null);
}

function changeZoom(zoom) {
  const view = viewer.getView();
  if (view) viewer.setView({...view, zoom: Math.max(minZoom, Math.min(maxZoom, zoom))});
}

function destinationInputs() {
  return {...target, localX: $('local-x').valueAsNumber, localY: $('local-y').valueAsNumber,
    z: $('local-z').valueAsNumber};
}

function editTarget() {
  if (!target) return;
  const next = destinationInputs();
  if (validLocal(next)) {
    target = next;
    destinationDetails();
    updateAnnotations();
    viewChanged();
  } else {
    updateHandoff(regionIndex.get(regionKey(target)), next);
  }
}

function bindControls() {
  bindLayers();
  $('refresh').addEventListener('click', load);
  $('fit').addEventListener('click', () => extent && viewer.fit(extent, {maxZoom: 0}));
  $('zoom-in').addEventListener('click', () => changeZoom(Math.floor((viewer.getView()?.zoom ?? 0) + 1e-6) + 1));
  $('zoom-out').addEventListener('click', () => changeZoom(Math.ceil((viewer.getView()?.zoom ?? 0) - 1e-6) - 1));
  $('zoom-slider').addEventListener('input', event => changeZoom(event.target.valueAsNumber));
  $('close-selection').addEventListener('click', () => setTarget(null));
  for (const id of ['local-x', 'local-y', 'local-z']) $(id).addEventListener('input', editTarget);
  $('destination-form').addEventListener('submit', event => {
    event.preventDefault();
    if (target) {
      const {zoom} = viewer.getView();
      viewer.setView({...worldDestination(target), zoom: classic ? zoom : Math.max(0, zoom)});
    }
  });
  $('copy-location').addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText($('open-viewer').href);
      $('handoff-status').textContent = 'Location link copied.';
    } catch {
      $('handoff-status').textContent = 'Copy unavailable. Use the Open in viewer link menu to copy the address.';
    }
  });
  $('search').addEventListener('input', () => {
    if (data && !classic) renderRegions(true);
    $('search-status').textContent = '';
  });
  $('search-form').addEventListener('submit', event => {
    event.preventDefault();
    if (!data) return;
    const query = $('search').value.trim().toLowerCase();
    if (classic) {
      classicQuery = query;
      const matches = renderRegions(true);
      const result = matches.find(item => item.name.toLowerCase() === query) || matches[0];
      if (result) focusRegion(result);
      return;
    }
    const match = $('search').value.match(/^\s*(\d+)\s*[,\s]\s*(\d+)\s*$/);
    const region = match ? regionIndex.get(`${Number(match[1])},${Number(match[2])}`) :
      data.regions.find(item => item.name?.toLowerCase() === query) || (query && matchingRegions()[0]);
    $('search-status').textContent = region ? '' : match ? 'No region at these coordinates.' : 'No region matches.';
    if (region) focusRegion(region);
  });
  $('show-live').addEventListener('click', () => {
    const first = settings.live.focus.find(region => regionIndex.has(regionKey(region)));
    if (first) viewer.fit(regionBounds(first), {maxZoom: 1});
  });
}

async function pollMetadata() {
  if (!data || data.sample || document.hidden || $('refresh').disabled) return;
  const generation = loadGeneration;
  try {
    const response = await fetch('/api/regions', {cache: 'no-store'});
    if (!response.ok) throw new Error();
    const details = await response.json();
    if (generation !== loadGeneration) return;
    data.regions = details.regions;
    data.metadataWarning = details.metadataWarning;
  } catch {
    if (generation !== loadGeneration) return;
    for (const region of data.regions) { region.online = null; region.users = null; }
    data.metadataWarning = 'Region details unavailable. Refresh to retry.';
  }
  if (target && !data.regions.some(region => regionKey(region) === regionKey(target))) target = null;
  indexRegions();
  destinationDetails();
  updateAnnotations();
  viewChanged();
  showNotice();
}

async function pollSample() {
  if (!data?.sample || document.hidden || $('refresh').disabled || pollingSample) return;
  const generation = loadGeneration;
  pollingSample = true;
  try {
    const response = await fetch(`/api/regions?since=${data.sampleRevision}`, {cache: 'no-store'});
    if (!response.ok) return;
    const {sampleRevision, regionChanges} = await response.json();
    if (generation !== loadGeneration) return;
    data.sampleRevision = sampleRevision;
    if (!regionChanges.length) return;
    for (const {x, y, online, users} of regionChanges) {
      const region = regionIndex.get(regionKey({x, y}));
      if (region) Object.assign(region, {online, users});
    }
    regionList.refresh();
    destinationDetails();
    updateAnnotations();
  } catch { /* The next poll can recover all changes since the last revision. */ }
  finally { pollingSample = false; }
}

async function startFeed() {
  if (!settings.live) return;
  $('live-controls').hidden = false;
  $('live-source').textContent = settings.live.sprites && !classic ? 'Anax-rendered sprites' :
    settings.live.synthetic ? 'Synthetic activity' : 'Configured relay';
  $('show-live').hidden = classic || !settings.live.focus.length;
  $('activity').hidden = false;
  const [{AvatarRole, createSubscriber, DemoActivityKinds, SpriteFeature},
    {paintActivity, paintClassicPeople, activitySummary}, spriteModule, serverSpriteModule] = await Promise.all([
    import('./live-subscriber.js'),
    import('./live-overlay.js'),
    settings.live.synthetic && !settings.live.sprites && !classic ? import('./demo-sprites.js') : null,
    settings.live.sprites && !classic ? import('./server-sprites.js') : null,
  ]);
  const renderedSprites = serverSpriteModule?.serverSprites(settings.live.sprites);
  subscriber = createSubscriber({url: settings.live.url, kinds: classic ? 1 : DemoActivityKinds,
    features: renderedSprites ? SpriteFeature : 0,
    onStatus: status => { $('live-status').textContent = status; },
    onChange: () => { if (document.hidden) renderedSprites?.clear(); }});
  const view = viewer.getView();
  if (view) subscriber.setViewport(view);
  const unclassifiedLegend = $('unknown-avatar-legend');
  let sprites, spritePixels;
  function frame(now) {
    const view = viewer.getView();
    const show = view && $('activity-toggle').checked;
    if (classic) {
      const people = show && view.zoom > -3 ? subscriber.classicPeople(now) : [];
      paintClassicPeople($('activity'), viewer.project, people, regionIndex);
      requestAnimationFrame(frame);
      return;
    }
    let scene = show ? subscriber.scene(now) : [];
    if (settings.live.synthetic && data?.sample) scene = scene.filter(region =>
      regionIndex.get(regionKey(region))?.online !== false);
    if (spriteModule && spritePixels !== tilePixels) {
      sprites = spriteModule.makeDemoSprites(tilePixels);
      spritePixels = tilePixels;
    }
    paintActivity($('activity'), viewer.project, scene, sprites, renderedSprites, now);
    unclassifiedLegend.hidden = !scene.some(region =>
      region.dots.some(dot => dot.kind === 1 && dot.avatarRole === AvatarRole.Unknown));
    const summary = activitySummary(scene);
    if ($('live-quality').textContent !== summary) $('live-quality').textContent = summary;
    requestAnimationFrame(frame);
  }
  requestAnimationFrame(frame);
}

async function start() {
  const [module] = await Promise.all([
    classic ? import('./classic-view.js') : import('./leaflet-view.js'),
    fetch('/api/demo', {cache: 'no-store'}).then(async response => {
      if (response.ok) settings = await response.json();
    }).catch(() => {}),
    classic ? null : new Promise((resolve, reject) => {
      const script = document.createElement('script');
      script.src = '/vendor/leaflet/leaflet.js';
      script.onload = resolve;
      script.onerror = reject;
      document.head.append(script);
    }),
  ]);
  const create = classic ? module.createClassicView : module.createLeafletView;
  viewer = create($('map'), {onView: viewChanged, onClick: choosePoint, onPointer: pointInfo, live: Boolean(settings.live),
    onTileError() { missingImages = true; showNotice(); }});
  bindControls();
  await load();
  void startFeed().catch(() => { $('live-status').textContent = 'Live activity unavailable'; });
  setInterval(pollSample, 2000);
  setInterval(pollMetadata, 15000);
}
void start().catch(() => notice('The map viewer could not start. Reload this page to retry.'));
