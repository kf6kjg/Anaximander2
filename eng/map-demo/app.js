import {anaxTile, gridPosition, tileKey, tilePlan} from './coordinates.js';
import {regionLabelLines} from './labels.js';

const $ = id => document.getElementById(id);
const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)').matches;
const map = L.map('map', {crs: L.CRS.Simple, zoomControl: false, minZoom: -10,
  maxZoom: 4, preferCanvas: true, fadeAnimation: !reducedMotion,
  zoomAnimation: !reducedMotion, attributionControl: true});
map.attributionControl.setPrefix('<a href="https://leafletjs.com">Leaflet</a>');
const annotations = L.layerGroup().addTo(map);
let data, raster, extent, selection, selectedKey, index;
let missingImages = 0;
const notice = message => { $('notice').textContent = message; $('notice').hidden = !message; };
const tileUrl = tile => `/tiles/${encodeURIComponent(tile.file)}`;
const regionBounds = ({x, y}) => [[y * 256, x * 256], [(y + 1) * 256, (x + 1) * 256]];

const AnaxLayer = L.GridLayer.extend({
  createTile(coords, done) {
    const canvas = document.createElement('canvas');
    canvas.width = canvas.height = 256;
    const ctx = canvas.getContext('2d');
    const plan = tilePlan(anaxTile(coords), data.tiles, index);
    // Deliberately missing regions are ocean. Failed known tiles are reported.
    const jobs = plan.map(part => new Promise(resolve => {
      const image = new Image();
      image.onload = () => { resolve({image, part}); };
      image.onerror = () => { missingImages++; resolve(null); };
      image.src = tileUrl(part.tile);
    }));
    Promise.all(jobs).then(results => {
      for (const result of results) if (result) {
        const {image, part} = result;
        ctx.drawImage(image, part.x, part.y, part.size, part.size);
      }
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

function renderRegions() {
  const query = $('search').value.replace(/\s/g, '').toLowerCase();
  const matches = data.regions.filter(region => `${region.name || ''}${region.x},${region.y}`.replace(/\s/g, '').toLowerCase().includes(query));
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
    image.className = 'region-swatch'; image.alt = ''; image.loading = 'lazy'; image.src = tileUrl(region);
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
  const z = Math.max(1, Math.min(8, 1 - Math.floor(map.getZoom())));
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
    data = next;
    index = new Map(data.tiles.map(tile => [tileKey(tile), tile]));
    missingImages = 0;
    $('source').textContent = data.sample ? 'Built-in sample map' : 'Public map directory';
    $('source-badge').textContent = data.sample ? 'SYNTHETIC' : 'READ ONLY';
    $('map-title').textContent = data.title;
    $('map-subtitle').textContent = `${data.regions.length.toLocaleString()} regions · ${data.tiles.length.toLocaleString()} pyramid tiles · north up`;
    $('region-count').textContent = data.regions.length.toLocaleString();
    $('map').style.backgroundImage = data.ocean ? `url("${tileUrl({file: data.ocean})}")` : '';
    renderRegions();
    const bounds = L.latLngBounds([]);
    // Parents include ocean padding; use inhabited base tiles to frame the grid.
    for (const tile of data.regions.length ? data.regions : data.tiles) {
      const span = 2 ** (tile.z - 1);
      bounds.extend([tile.y * 256, tile.x * 256]);
      bounds.extend([(tile.y + span) * 256, (tile.x + span) * 256]);
    }
    extent = bounds.isValid() ? bounds : L.latLngBounds([[0, 0], [256, 256]]);
    if (raster) raster.remove();
    const maxZ = data.tiles.reduce((max, tile) => Math.max(max, tile.z), 1);
    raster = new AnaxLayer({minNativeZoom: 1 - maxZ, maxNativeZoom: 0,
      minZoom: -10, maxZoom: 4, noWrap: true, keepBuffer: 1, bounds: extent,
      attribution: data.sample ? 'Synthetic sample · Anaximander' : 'Anaximander map output'}).addTo(map);
    if (shouldFit) map.fitBounds(extent, {padding: [70, 85], maxZoom: 0});
    if (selectedKey) {
      const region = data.regions.find(r => `${r.x},${r.y}` === selectedKey);
      if (region) selectRegion(region, false); else clearSelection();
    }
    notice(data.metadataWarning || (data.sample ? 'Synthetic sample map. Select a public map directory at launch to explore your grid.' :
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
$('zoom-in').addEventListener('click', () => map.zoomIn());
$('zoom-out').addEventListener('click', () => map.zoomOut());
$('close-selection').addEventListener('click', clearSelection);
$('grid-toggle').addEventListener('change', drawAnnotations);
$('labels-toggle').addEventListener('change', drawAnnotations);
$('search').addEventListener('input', () => { if (data) renderRegions(); $('search-status').textContent = ''; });
$('search-form').addEventListener('submit', event => {
  event.preventDefault();
  const match = $('search').value.match(/^\s*(\d+)\s*[,\s]\s*(\d+)\s*$/);
  if (!data) return;
  const query = $('search').value.trim().toLowerCase();
  const region = match ? data.regions.find(r => r.x === Number(match[1]) && r.y === Number(match[2])) :
    data.regions.find(r => r.name && r.name.toLowerCase() === query);
  if (!region) {
    $('search-status').textContent = match ? 'No base tile at these coordinates.' : 'Enter a region name or grid coordinates as X, Y.';
    return;
  }
  $('search-status').textContent = ''; selectRegion(region);
});
map.on('moveend zoomend', updateView);
map.on('mousemove', event => {
  const p = gridPosition(event.latlng);
  $('position').textContent = `Grid ${p.x}, ${p.y}  /  Local ${p.localX}, ${p.localY} m`;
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
