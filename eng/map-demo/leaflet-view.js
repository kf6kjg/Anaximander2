import {anaxTile, nativeMaxZoom, oceanCells, tilePlan, wheelZoomDelta} from './coordinates.js';
import {regionLabelLines} from './labels.js';

const leafletBounds = ({west, south, east, north}) => [[south, west], [north, east]];
const regionBounds = ({x, y}) => [[y * 256, x * 256], [(y + 1) * 256, (x + 1) * 256]];
const tileUrl = tile => `/tiles/${encodeURIComponent(tile.file)}`;
// A transparent pixel lets Leaflet anchor a CSS pattern to a geographic bounding box.
const transparentPixel = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII=';

export function createLeafletView(container, {onView, onClick, onPointer, onTileError, live}) {
  const L = window.L;
  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const map = L.map(container, {crs: L.CRS.Simple, zoomControl: false, minZoom: -10,
    maxZoom: 4, maxBoundsViscosity: .7, preferCanvas: true, zoomSnap: 0, zoomDelta: 1,
    scrollWheelZoom: false, fadeAnimation: !reducedMotion, zoomAnimation: !live && !reducedMotion});
  map.attributionControl.setPrefix('<a href="https://leafletjs.com">Leaflet</a>');
  const offlinePane = map.createPane('offlineRegions');
  offlinePane.style.zIndex = 350;
  offlinePane.style.pointerEvents = 'none';
  const annotations = L.layerGroup().addTo(map);
  const targetLayer = L.layerGroup().addTo(map);
  let catalog, raster, settings, lastWheel = 0;

  container.addEventListener('wheel', event => {
    event.preventDefault();
    const change = wheelZoomDelta(event, map.getSize().y);
    if (!change || !getView()) return;
    const now = performance.now();
    const discrete = event.deltaMode !== 0 || Math.abs(event.deltaY) >= 50;
    const zoom = Math.max(map.getMinZoom(), Math.min(map.getMaxZoom(), map.getZoom() + change));
    map.setZoomAround(map.mouseEventToContainerPoint(event), zoom,
      {animate: !live && discrete && !reducedMotion && now - lastWheel > 250});
    lastWheel = now;
  }, {passive: false});

  const AnaxLayer = L.GridLayer.extend({
    createTile(coords, done) {
      const source = catalog;
      const canvas = document.createElement('canvas');
      const k = Math.min(2, window.devicePixelRatio || 1);
      canvas.width = canvas.height = Math.round(256 * k);
      const ctx = canvas.getContext('2d');
      ctx.imageSmoothingQuality = 'high';
      const request = anaxTile(coords);
      const plan = tilePlan(request, source.data.tiles, source.index);
      const draw = (image, {x, y, size}) => {
        const left = Math.floor(x * k), top = Math.floor(y * k);
        ctx.drawImage(image, left, top, Math.ceil((x + size) * k) - left, Math.ceil((y + size) * k) - top);
      };
      ctx.fillStyle = source.oceanColor;
      ctx.fillRect(0, 0, canvas.width, canvas.height);
      if (source.ocean) for (const cell of oceanCells(request)) draw(source.ocean, cell);
      Promise.all(plan.map(async part => ({part, image: await source.loadImage(tileUrl(part.tile))}))).then(results => {
        for (const {image, part} of results) {
          if (image) draw(image, part);
          else if (catalog === source) onTileError();
        }
        done(null, canvas);
      });
      return canvas;
    },
  });

  function getView() {
    if (!Number.isFinite(map.getZoom())) return null;
    const center = map.getCenter(), bounds = map.getBounds();
    return {x: center.lng, y: center.lat, zoom: map.getZoom(),
      west: bounds.getWest(), south: bounds.getSouth(), east: bounds.getEast(), north: bounds.getNorth()};
  }

  function drawAnnotations() {
    if (!settings || !getView()) return;
    annotations.clearLayers();
    const {regions, showGrid, showLabels} = settings;
    const visible = map.getBounds();
    const labels = showLabels && map.getZoom() >= -1;
    const width = 256 * map.options.crs.scale(map.getZoom());
    const hatch = width >= 12;
    if (!showGrid && !labels && !hatch) return;
    const inView = regions.filter(region => visible.intersects(regionBounds(region)));
    if (inView.length > 400) return;
    for (const region of inView) {
      if (hatch && region.online === false) {
        L.imageOverlay(transparentPixel, regionBounds(region), {
          pane: 'offlineRegions', className: 'offline-region-hatch', alt: '',
        }).addTo(annotations);
      }
      if (showGrid) L.rectangle(regionBounds(region), {color: '#f2f3d4', weight: 1,
        opacity: .3, fill: false, dashArray: '3 5', interactive: false}).addTo(annotations);
      if (!labels) continue;
      const content = document.createElement('div');
      for (const line of regionLabelLines(region)) {
        const row = document.createElement('div');
        row.textContent = line;
        content.append(row);
      }
      L.marker([region.y * 256, region.x * 256], {
        interactive: false, keyboard: false,
        icon: L.divIcon({className: 'region-label', html: content,
          iconSize: [Math.max(0, width - 16), 48], iconAnchor: [-8, 56]}),
      }).addTo(annotations);
    }
  }

  map.on('move zoom resize', onView);
  map.on('moveend zoomend', drawAnnotations);
  map.on('click', event => onClick(event.latlng.lng, event.latlng.lat));
  map.on('mousemove', event => onPointer(event.latlng.lng, event.latlng.lat));
  new ResizeObserver(() => map.invalidateSize({animate: false, pan: false})).observe(container);

  return {
    setCatalog(next) {
      if (raster) raster.remove();
      catalog = next;
      const {data, extent, minZoom, maxZoom, tilePixels} = next;
      map.setMaxZoom(maxZoom);
      map.setMaxBounds(L.latLngBounds(leafletBounds(extent)).pad(1));
      container.style.backgroundColor = next.oceanColor;
      // At distant zooms, compose larger view tiles through tilePlan. Clamping
      // to the coarsest file level would instead shrink each canvas and make
      // Leaflet allocate a screenful of tiny canvases, including for ocean.
      raster = new AnaxLayer({maxNativeZoom: nativeMaxZoom(tilePixels),
        minZoom, maxZoom, noWrap: true, keepBuffer: 1,
        attribution: data.sample ? 'Synthetic sample · Anaximander' : 'Anaximander map output'}).addTo(map);
    },
    getView,
    setView({x, y, zoom}) { map.setView([y, x], zoom, {animate: false}); },
    fit(bounds, {maxZoom}) {
      const size = map.getSize();
      map.fitBounds(leafletBounds(bounds), {
        padding: [Math.min(70, size.x / 4), Math.min(85, size.y / 4)], maxZoom, animate: false,
      });
    },
    setAnnotations(next) {
      settings = next;
      drawAnnotations();
      targetLayer.clearLayers();
      if (next.destination) {
        const {x, y} = next.destination;
        const region = {x: Math.floor(x / 256), y: Math.floor(y / 256)};
        L.rectangle(regionBounds(region), {color: '#f1bd78', weight: 2, fillColor: '#edbc7b',
          fillOpacity: .08, interactive: false}).addTo(targetLayer);
        L.marker([y, x], {interactive: false, keyboard: false,
          icon: L.divIcon({className: 'destination-marker', iconSize: [18, 18]})}).addTo(targetLayer);
      }
    },
    project(x, y) { return map.latLngToContainerPoint([y, x]); },
  };
}
