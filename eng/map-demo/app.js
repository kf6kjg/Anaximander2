import {anaxTile, gridPosition, nativeMaxZoom, oceanCells, tileKey, tilePlan, wheelZoomDelta} from './coordinates.js';
import {regionLabelLines} from './labels.js';

const $ = id => document.getElementById(id);
const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)').matches;
const map = L.map('map', {crs: L.CRS.Simple, zoomControl: false, minZoom: -10,
  maxZoom: 4, maxBoundsViscosity: .7, preferCanvas: true,
  // Fractional zoom: the wheel is handled below, in proportion to the scroll distance.
  zoomSnap: 0, zoomDelta: 1, scrollWheelZoom: false, fadeAnimation: !reducedMotion,
  zoomAnimation: !reducedMotion, attributionControl: true});
map.attributionControl.setPrefix('<a href="https://leafletjs.com">Leaflet</a>');
const annotations = L.layerGroup().addTo(map);

// Wheel/trackpad/pinch zoom keeps the point under the cursor fixed. A discrete notch
// glides; a stream of small deltas is applied directly so it follows the fingers.
let lastWheel = 0;
map.getContainer().addEventListener('wheel', event => {
  event.preventDefault(); // also stops ctrl+wheel from zooming the page
  const change = wheelZoomDelta(event, map.getSize().y);
  if (!change) return;
  const now = performance.now();
  const discrete = event.deltaMode !== 0 || Math.abs(event.deltaY) >= 50;
  const zoom = Math.max(map.getMinZoom(), Math.min(map.getMaxZoom(), map.getZoom() + change));
  map.setZoomAround(map.mouseEventToContainerPoint(event), zoom,
    {animate: discrete && !reducedMotion && now - lastWheel > 250});
  lastWheel = now;
}, {passive: false});
let data, raster, extent, selection, selectedKey, index;
let missingImages = 0, tilePixels = 256, tileImage;
const notice = message => { $('notice').textContent = message; $('notice').hidden = !message; };
const tileUrl = tile => `/tiles/${encodeURIComponent(tile.file)}`;
const hasTile = region => Boolean(region.file);
const regionBounds = ({x, y}) => [[y * 256, x * 256], [(y + 1) * 256, (x + 1) * 256]];

// Decoded images are shared between map tiles, so a 1024 px region tile that
// backs several magnified Leaflet tiles is fetched and decoded once. Small LRU.
const images = new Map();
function loadImage(url) {
  if (images.has(url)) {
    const cached = images.get(url);
    images.delete(url); images.set(url, cached);
    return cached;
  }
  const pending = new Promise(resolve => {
    const image = new Image();
    image.decoding = 'async';
    image.onload = () => resolve(image);
    image.onerror = () => { images.delete(url); resolve(null); };
    image.src = url;
  });
  images.set(url, pending);
  while (images.size > 48) images.delete(images.keys().next().value);
  return pending;
}

let ocean = null;       // the repeating far-ocean image, when the output has one
let oceanColor = '#25484e'; // its mean, for cells too small to draw
function averageColor(image) {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = 16;
  const ctx = canvas.getContext('2d', {willReadFrequently: true});
  ctx.imageSmoothingQuality = 'high';
  ctx.drawImage(image, 0, 0, 16, 16);
  const pixels = ctx.getImageData(0, 0, 16, 16).data;
  const sum = [0, 0, 0];
  for (let i = 0; i < pixels.length; i += 4) for (let c = 0; c < 3; c++) sum[c] += pixels[i + c];
  return `rgb(${sum.map(v => Math.round(v / 256)).join(',')})`;
}

const AnaxLayer = L.GridLayer.extend({
  createTile(coords, done) {
    const canvas = document.createElement('canvas');
    // Backing store follows the screen (up to 2x); a tile is always 256 CSS pixels.
    const k = Math.min(2, Math.ceil(window.devicePixelRatio || 1));
    canvas.width = canvas.height = 256 * k;
    const ctx = canvas.getContext('2d');
    ctx.imageSmoothingQuality = 'high';
    const request = anaxTile(coords);
    const plan = tilePlan(request, data.tiles, index);
    // Rounded outwards so neighbouring pieces overlap instead of leaving hairlines.
    const draw = (image, {x, y, size}) => {
      const x0 = Math.floor(x * k), y0 = Math.floor(y * k);
      ctx.drawImage(image, x0, y0, Math.ceil((x + size) * k) - x0, Math.ceil((y + size) * k) - y0);
    };
    // Ocean first: everything outside the output, and the water between pieces, is
    // the same repeating far tile the renderer reduces into its own zoom tiles.
    ctx.fillStyle = oceanColor;
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    if (ocean) for (const cell of oceanCells(request)) draw(ocean, cell);
    // Failed known tiles are reported; positions with no file are simply ocean.
    Promise.all(plan.map(part => loadImage(tileUrl(part.tile)).then(image => {
      if (!image) missingImages++;
      return {image, part};
    }))).then(results => {
      for (const {image, part} of results) if (image) draw(image, part);
      if (missingImages) notice('Some tiles could not be loaded. Refresh to rescan the output and retry.');
      done(null, canvas);
    });
    return canvas;
  }
});

function selectRegion(region, fly = true) {
  selectedKey = `${region.x},${region.y}`;
  if (selection) selection.remove();
  selection = L.rectangle(regionBounds(region), {color: '#f1bd78', weight: 2,
    fillColor: '#edbc7b', fillOpacity: .08, interactive: false}).addTo(map);
  $('selection-title').textContent = regionLabelLines(region)[0];
  $('selection-detail').textContent = `${region.x}, ${region.y} · ${regionLabelLines(region)[1]} · 256 × 256 m`;
  $('selection').hidden = false;
  document.querySelectorAll('.region').forEach(button => {
    const active = button.dataset.key === selectedKey;
    button.classList.toggle('active', active);
    button.setAttribute('aria-pressed', String(active));
  });
  if (fly) map.fitBounds(regionBounds(region), {padding: [65, 85], maxZoom: 1, animate: !reducedMotion});
}

function clearSelection() {
  if (selection) selection.remove();
  selection = null;
  selectedKey = null;
  $('selection').hidden = true;
  document.querySelectorAll('.region').forEach(button => {
    button.classList.remove('active'); button.setAttribute('aria-pressed', 'false');
  });
}

const matchingRegions = () => {
  const query = $('search').value.replace(/\s/g, '').toLowerCase();
  return data.regions.filter(region => `${region.name || ''}${region.x},${region.y}`.replace(/\s/g, '').toLowerCase().includes(query));
};

function renderRegions() {
  const matches = matchingRegions();
  const fragment = document.createDocumentFragment();
  for (const region of matches.slice(0, 100)) {
    const item = document.createElement('div');
    item.setAttribute('role', 'listitem');
    const button = document.createElement('button');
    button.className = 'region';
    button.dataset.key = `${region.x},${region.y}`;
    button.setAttribute('aria-pressed', String(button.dataset.key === selectedKey));
    button.classList.toggle('active', button.dataset.key === selectedKey);
    const image = document.createElement('img');
    image.className = 'region-swatch'; image.alt = ''; image.loading = 'lazy'; image.decoding = 'async';
    if (hasTile(region)) image.src = tileUrl(region); else image.classList.add('unrendered');
    const label = document.createElement('span'); label.textContent = regionLabelLines(region)[0];
    const detail = document.createElement('small'); detail.textContent = `${region.x}, ${region.y} · ${regionLabelLines(region)[1]}`;
    label.append(detail);
    const arrow = document.createElement('span'); arrow.className = 'arrow'; arrow.textContent = '↗';
    button.append(image, label, arrow);
    button.addEventListener('click', () => selectRegion(region));
    item.append(button); fragment.append(item);
  }
  if (!matches.length || matches.length > 100) {
    const message = document.createElement('p'); message.className = 'empty';
    message.textContent = !data.regions.length ? 'No base tiles found. Render map output, then refresh.' :
      !matches.length ? 'No matching regions.' : 'Showing 100 regions. Search coordinates to narrow the list.';
    fragment.append(message);
  }
  $('regions').replaceChildren(fragment);
}

function drawAnnotations() {
  if (!data) return;
  annotations.clearLayers();
  const visible = map.getBounds();
  const showGrid = $('grid-toggle').checked;
  const showLabels = $('labels-toggle').checked && map.getZoom() >= -1;
  if (!showGrid && !showLabels) return;
  const regions = data.regions.filter(r => visible.intersects(regionBounds(r)));
  // Avoid thousands of SVG/canvas overlays at a grid-wide overview.
  if (regions.length > 400) return;
  for (const region of regions) {
    if (showGrid) L.rectangle(regionBounds(region), {color: '#f2f3d4', weight: 1,
      opacity: .3, fill: false, dashArray: '3 5', interactive: false}).addTo(annotations);
    if (showLabels) {
      const content = document.createElement('div');
      for (const line of regionLabelLines(region)) {
        const row = document.createElement('div');
        row.textContent = line; // Region names are data, never markup.
        content.append(row);
      }
      const width = 256 * map.options.crs.scale(map.getZoom());
      L.marker([region.y * 256, region.x * 256], {
        interactive: false, keyboard: false,
        icon: L.divIcon({className: 'region-label', html: content,
          iconSize: [Math.max(0, width - 16), 48], iconAnchor: [-8, 56]})}).addTo(annotations);
    }
  }
}

function updateView() {
  drawAnnotations();
  if (!data) return;
  const z = Math.max(1, Math.min(8, 1 - Math.round(map.getZoom())));
  $('tile-state').textContent = `${data.sample ? 'Sample' : 'Local'} tiles · Anax zoom ${z}`;
  const meters = 100 / map.options.crs.scale(map.getZoom());
  const rounded = 10 ** Math.floor(Math.log10(meters));
  const distance = Math.floor(meters / rounded) * rounded;
  $('scale').style.width = `${distance * map.options.crs.scale(map.getZoom())}px`;
  $('scale').textContent = distance >= 1000 ? `${distance / 1000} km` : `${distance} m`;
  $('zoom-in').disabled = map.getZoom() >= map.getMaxZoom();
  $('zoom-out').disabled = map.getZoom() <= map.getMinZoom();
}

async function load(initial = false) {
  $('refresh').disabled = true;
  try {
    const shouldFit = initial || !data?.tiles.length;
    const response = await fetch('/api/map', {cache: 'no-store'});
    if (!response.ok) throw new Error(`Map catalog returned HTTP ${response.status}`);
    const next = await response.json();
    images.clear();
    data = next;
    index = new Map(data.tiles.map(tile => [tileKey(tile), tile]));
    missingImages = 0;
    // The finest level's pixel size sets the native zoom, so 1024 px tiles stay sharp
    // when magnified. Ocean and one base tile are fetched before the layer exists.
    const firstBase = data.tiles.find(tile => tile.z === 1);
    [ocean, tileImage] = await Promise.all([data.ocean ? loadImage(tileUrl({file: data.ocean})) : null,
      firstBase ? loadImage(tileUrl(firstBase)) : null]);
    oceanColor = ocean ? averageColor(ocean) : '#25484e';
    $('map').style.backgroundColor = $('map-shell').style.backgroundColor = oceanColor;
    tilePixels = tileImage ? tileImage.naturalWidth : 256;
    $('source').textContent = data.sample ? 'Built-in sample map' : 'Public map directory';
    $('source-badge').textContent = data.sample ? 'SYNTHETIC' : 'READ ONLY';
    $('map-title').textContent = data.title;
    $('map-subtitle').textContent = `${data.regions.length.toLocaleString()} regions · ${data.tiles.length.toLocaleString()} tiles${data.ringTiles ? ` (${data.ringTiles.toLocaleString()} ocean)` : ''} · ${tilePixels} px · north up`;
    $('region-count').textContent = data.regions.length.toLocaleString();
    renderRegions();
    const bounds = L.latLngBounds([]);
    // Frame the regions themselves: ancestors carry ocean padding and the ring is
    // water, so neither belongs in the overview extent.
    for (const region of data.regions) {
      bounds.extend([region.y * 256, region.x * 256]);
      bounds.extend([(region.y + 1) * 256, (region.x + 1) * 256]);
    }
    if (!bounds.isValid()) for (const tile of data.tiles) {
      const span = 2 ** (tile.z - 1);
      bounds.extend([tile.y * 256, tile.x * 256]);
      bounds.extend([(tile.y + span) * 256, (tile.x + span) * 256]);
    }
    extent = bounds.isValid() ? bounds : L.latLngBounds([[0, 0], [256, 256]]);
    if (raster) raster.remove();
    const maxZ = data.tiles.reduce((max, tile) => Math.max(max, tile.z), 1);
    const nativeMax = nativeMaxZoom(tilePixels);
    // Tiles exist for the region and its surroundings only; everywhere else is ocean,
    // so the layer has no bounds, and panning is limited instead.
    map.setMaxZoom(nativeMax + 2);
    map.setMaxBounds(extent.pad(1));
    raster = new AnaxLayer({minNativeZoom: 1 - maxZ, maxNativeZoom: nativeMax,
      minZoom: -10, maxZoom: nativeMax + 2, noWrap: true, keepBuffer: 1,
      attribution: data.sample ? 'Synthetic sample · Anaximander' : 'Anaximander map output'}).addTo(map);
    if (shouldFit) map.fitBounds(extent, {padding: [70, 85], maxZoom: 0});
    if (selectedKey) {
      const region = data.regions.find(r => `${r.x},${r.y}` === selectedKey);
      if (region) selectRegion(region, false); else clearSelection();
    }
    notice(data.metadataWarning || data.ringWarning || (data.sample ? 'Synthetic sample map. Select a public map directory at launch to explore your grid.' :
      !data.tiles.length ? 'No public tiles found. Check the map directory and tile filename format, then refresh.' : ''));
    updateView();
  } catch (error) {
    notice(`Could not load map output. ${error.message}. Use Refresh to try again.`);
    $('tile-state').textContent = 'Map unavailable';
    if (!data) { $('source').textContent = 'Connection unavailable'; map.setView([128, 128], 0); }
  } finally {
    $('refresh').disabled = false;
  }
}

$('refresh').addEventListener('click', () => load(!data));
$('fit').addEventListener('click', () => extent && map.fitBounds(extent, {padding: [70, 85], maxZoom: 0}));
// Buttons step to the next whole level, so a wheel zoom lands on crisp native tiles.
$('zoom-in').addEventListener('click', () => map.setZoom(Math.floor(map.getZoom() + 1e-6) + 1));
$('zoom-out').addEventListener('click', () => map.setZoom(Math.ceil(map.getZoom() - 1e-6) - 1));
$('close-selection').addEventListener('click', clearSelection);
$('grid-toggle').addEventListener('change', drawAnnotations);
$('labels-toggle').addEventListener('change', drawAnnotations);
$('search').addEventListener('input', () => { if (data) renderRegions(); $('search-status').textContent = ''; });
$('search-form').addEventListener('submit', event => {
  event.preventDefault();
  const match = $('search').value.match(/^\s*(\d+)\s*[,\s]\s*(\d+)\s*$/);
  if (!data) return;
  const query = $('search').value.trim().toLowerCase();
  // Coordinates, then an exact name, then the first region the list is showing.
  const region = match ? data.regions.find(r => r.x === Number(match[1]) && r.y === Number(match[2])) :
    data.regions.find(r => r.name && r.name.toLowerCase() === query) || (query && matchingRegions()[0]);
  if (!region) {
    $('search-status').textContent = match ? 'No region at these coordinates.' : 'No region matches. Enter a name or grid coordinates as X, Y.';
    return;
  }
  $('search-status').textContent = ''; selectRegion(region);
});
map.on('moveend zoomend', updateView);
map.on('mousemove', event => {
  const p = gridPosition(event.latlng);
  const here = data && data.regions.find(r => r.x === p.x && r.y === p.y);
  $('position').textContent = `${here?.name ? here.name + '  ·  ' : ''}Grid ${p.x}, ${p.y}  /  Local ${p.localX}, ${p.localY} m`;
});
map.on('click', event => {
  if (!data) return;
  const p = gridPosition(event.latlng);
  const region = data.regions.find(r => r.x === p.x && r.y === p.y);
  if (region) selectRegion(region, false); else clearSelection();
});
new ResizeObserver(() => map.invalidateSize()).observe($('map'));
load(true);

// Refresh database counts/status without fetching or rebuilding the tile imagery.
setInterval(async () => {
  if (!data || data.sample || document.hidden || $('refresh').disabled) return;
  try {
    const response = await fetch('/api/regions', {cache: 'no-store'});
    if (!response.ok) throw new Error();
    const details = await response.json();
    data.regions = details.regions;
    const oldWarning = data.metadataWarning;
    data.metadataWarning = details.metadataWarning;
    renderRegions();
    drawAnnotations();
    if (selectedKey) {
      const region = data.regions.find(r => `${r.x},${r.y}` === selectedKey);
      if (region) selectRegion(region, false); else clearSelection();
    }
    if (details.metadataWarning || oldWarning) notice(details.metadataWarning || '');
  } catch {
    // A failed lookup is unknown, never proof that a region is offline or empty.
    for (const region of data.regions) { region.online = null; region.users = null; }
    renderRegions();
    drawAnnotations();
    if (selectedKey) {
      const region = data.regions.find(r => `${r.x},${r.y}` === selectedKey);
      if (region) selectRegion(region, false);
    }
    notice('Region details unavailable. Refresh to retry.');
  }
}, 15000);
