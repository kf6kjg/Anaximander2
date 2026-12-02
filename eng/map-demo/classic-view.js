import {tileKey, tilePlan, wheelZoomDelta} from './coordinates.js';

const clamp = (value, min, max) => Math.max(min, Math.min(max, value));
const regionSize = 256;

export function projectPoint(view, width, height, x, y) {
  const scale = 2 ** view.zoom;
  return {x: width / 2 + (x - view.x) * scale, y: height / 2 - (y - view.y) * scale};
}

export function worldPoint(view, width, height, x, y) {
  const scale = 2 ** view.zoom;
  return {x: view.x + (x - width / 2) / scale, y: view.y - (y - height / 2) / scale};
}

export function anchoredView(anchor, screen, zoom, width, height) {
  const scale = 2 ** zoom;
  return {zoom, x: anchor.x - (screen.x - width / 2) / scale,
    y: anchor.y + (screen.y - height / 2) / scale};
}

export function viewBounds(view, width, height) {
  const halfMeterPerPixel = 0.5 / 2 ** view.zoom;
  return {west: view.x - width * halfMeterPerPixel, east: view.x + width * halfMeterPerPixel,
    south: view.y - height * halfMeterPerPixel, north: view.y + height * halfMeterPerPixel};
}

export function boundedCenter(view, extent, width, height) {
  const scale = 2 ** view.zoom;
  function limit(value, low, high, pixels) {
    const margin = high - low;
    const halfView = pixels / (2 * scale);
    const min = low - margin + halfView, max = high + margin - halfView;
    return min <= max ? clamp(value, min, max) : (low + high) / 2;
  }
  return {x: limit(view.x, extent.west, extent.east, width),
    y: limit(view.y, extent.south, extent.north, height), zoom: view.zoom};
}

export function fittedView(bounds, width, height, maxZoom) {
  const available = (size, pad) => Math.max(size / 2, size - pad * 2, 1);
  const zoom = Math.log2(Math.min(available(width, 70) / (bounds.east - bounds.west),
    available(height, 85) / (bounds.north - bounds.south)));
  return {x: (bounds.west + bounds.east) / 2, y: (bounds.south + bounds.north) / 2,
    zoom: Math.min(maxZoom, zoom)};
}

function tileWindow(bounds, zoom) {
  const z = clamp(1 - Math.round(zoom), 1, 8);
  const meters = regionSize * 2 ** (z - 1);
  return {z, left: Math.floor(bounds.west / meters), right: Math.ceil(bounds.east / meters),
    bottom: Math.floor(bounds.south / meters), top: Math.ceil(bounds.north / meters)};
}

// Group available children by requested cell once. Sparse overviews otherwise scan the
// entire catalog for each empty cell. Large source images stay at native resolution.
export function rasterPlan({z, left, right, bottom, top}, tiles, index) {
  const span = 2 ** (z - 1);
  const children = new Map();
  if (z > 1) for (const tile of tiles) {
    if (tile.z >= z) continue;
    const col = Math.floor(tile.x / span), row = Math.floor(tile.y / span);
    if (col < left || col >= right || row < bottom || row >= top) continue;
    const key = tileKey({z, x: col * span, y: row * span});
    if (!children.has(key)) children.set(key, []);
    children.get(key).push(tile);
  }
  const pieces = [];
  for (let col = left; col < right; col++) for (let row = bottom; row < top; row++) {
    const request = {z, x: col * span, y: row * span};
    const parts = tilePlan(request, children.get(tileKey(request)) || [], index);
    for (const {tile} of parts) {
      // A parent can cross several requests. Clip it to this request so adjacent
      // cells retain their own exact imagery irrespective of drawing order.
      const tileSpan = 2 ** (tile.z - 1);
      pieces.push({tile, west: Math.max(tile.x, request.x) * regionSize,
        south: Math.max(tile.y, request.y) * regionSize,
        east: Math.min(tile.x + tileSpan, request.x + span) * regionSize,
        north: Math.min(tile.y + tileSpan, request.y + span) * regionSize});
    }
  }
  return pieces;
}

export function createClassicView(container, {onView, onClick, onPointer, onTileError} = {}) {
  container.classList.add('classic-map');
  function addCanvas() {
    const canvas = document.createElement('canvas');
    canvas.className = 'classic-map-canvas';
    canvas.setAttribute('aria-hidden', 'true');
    container.append(canvas);
    return canvas;
  }
  const raster = addCanvas(), ink = addCanvas();
  const saved = document.createElement('canvas');
  let snapshot, catalog, annotations = {}, frame, windowKey, pieces = [], entries = new Map();
  let failed = new Set(), width = 0, height = 0, dpr = 1, rasterDirty = true;
  let view = {x: 128, y: 128, zoom: 0};
  const project = (x, y) => projectPoint(view, width, height, x, y);
  const unproject = ({x, y}) => worldPoint(view, width, height, x, y);
  // Firestorm sizes its lowest zoom to a 512-region square and stops at
  // one pixel per region. The upper end is the world-map slider's +4.
  const minZoom = () => Math.log2(Math.max(1, Math.floor(Math.min(width, height) / 512 / .2) * .2) / 256);
  const zoomLimit = zoom => clamp(zoom, minZoom(), 4);

  function schedule(withRaster = false) {
    rasterDirty ||= withRaster;
    if (!frame && width && height) frame = requestAnimationFrame(() => {
      frame = null;
      if (!width || !height) return;
      if (rasterDirty) drawRaster();
      rasterDirty = false;
      drawAnnotations();
    });
  }

  function setView(next) {
    const zoom = zoomLimit(next.zoom);
    const e = catalog?.extent;
    const {x, y} = e ? boundedCenter({...next, zoom}, e, width, height) : next;
    if (x === view.x && y === view.y && zoom === view.zoom) return;
    view = {x, y, zoom};
    schedule(true);
    onView?.();
  }

  function resize() {
    const w = container.clientWidth, h = container.clientHeight;
    const ratio = Math.min(2, window.devicePixelRatio || 1);
    if (w === width && h === height && ratio === dpr) return;
    width = w; height = h; dpr = ratio;
    for (const canvas of [raster, ink]) {
      canvas.width = Math.round(w * ratio);
      canvas.height = Math.round(h * ratio);
    }
    setView(view);
    schedule(true);
    if (width && height) onView?.();
  }
  new ResizeObserver(resize).observe(container);

  function updatePieces() {
    const bounds = viewBounds(view, width, height);
    const cell = tileWindow(bounds, view.zoom);
    const key = [cell.z, cell.left, cell.right, cell.bottom, cell.top].join('/');
    if (key === windowKey) return;
    windowKey = key;
    pieces = rasterPlan(cell, catalog.data.tiles, catalog.index);
    const previous = entries;
    entries = new Map();
    for (const {tile} of pieces) {
      if (entries.has(tile.file) || failed.has(tile.file)) continue;
      let entry = previous.get(tile.file);
      if (!entry) {
        entry = {image: null, pending: true};
        const current = catalog;
        catalog.loadImage('/tiles/' + encodeURIComponent(tile.file)).then(image => {
          entry.image = image;
          entry.pending = false;
          if (current !== catalog || entries.get(tile.file) !== entry) return;
          if (!image) {
            failed.add(tile.file);
            onTileError?.();
          }
          schedule(true);
        });
      }
      entries.set(tile.file, entry);
    }
  }

  function drawRaster() {
    const ctx = raster.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.fillStyle = catalog?.oceanColor || '#25484e';
    ctx.fillRect(0, 0, width, height);
    if (!catalog) return;
    updatePieces();
    const scale = 2 ** view.zoom;
    const cell = regionSize * scale;
    const bounds = viewBounds(view, width, height);
    ctx.imageSmoothingQuality = 'high';
    if (catalog.ocean && cell >= 64) {
      const start = project(Math.floor(bounds.west / regionSize) * regionSize,
        Math.ceil(bounds.north / regionSize) * regionSize);
      for (let y = start.y; y < height; y += cell) for (let x = start.x; x < width; x += cell) {
        ctx.drawImage(catalog.ocean, x, y, cell + .5 / dpr, cell + .5 / dpr);
      }
    }

    const pending = [...entries.values()].some(entry => entry.pending);
    if (pending && snapshot) {
      const nw = project(snapshot.west, snapshot.north);
      ctx.drawImage(saved, nw.x, nw.y, (snapshot.east - snapshot.west) * scale,
        (snapshot.north - snapshot.south) * scale);
    }
    for (const {tile, west, south, east, north} of pieces) {
      const image = entries.get(tile.file)?.image;
      if (!image) continue;
      const size = regionSize * 2 ** (tile.z - 1);
      const factor = image.naturalWidth / size, factorY = image.naturalHeight / size;
      const nw = project(west, north), se = project(east, south);
      const snap = v => Math.round(v * dpr) / dpr;
      ctx.drawImage(image, (west - tile.x * regionSize) * factor,
        (tile.y * regionSize + size - north) * factorY, (east - west) * factor,
        (north - south) * factorY, snap(nw.x), snap(nw.y), snap(se.x) - snap(nw.x),
        snap(se.y) - snap(nw.y));
    }
    if (!pending) {
      if (saved.width !== raster.width) saved.width = raster.width;
      if (saved.height !== raster.height) saved.height = raster.height;
      saved.getContext('2d').drawImage(raster, 0, 0);
      snapshot = bounds;
    }
  }

  function drawAnnotations() {
    const ctx = ink.getContext('2d');
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, width, height);
    const cell = regionSize * 2 ** view.zoom;
    if (annotations.regions) {
      const bounds = viewBounds(view, width, height);
      const regions = (annotations.regions || []).filter(r => r.x * regionSize < bounds.east &&
        (r.x + 1) * regionSize > bounds.west && r.y * regionSize < bounds.north &&
        (r.y + 1) * regionSize > bounds.south);
      ctx.font = 'bold 11px system-ui, sans-serif';
      ctx.lineJoin = 'round';
      if (regions.length <= 400) for (const region of regions) {
        const corner = project(region.x * regionSize, (region.y + 1) * regionSize);
        if (region.online === false) {
          ctx.fillStyle = 'rgba(51,0,0,.4)';
          ctx.fillRect(corner.x, corner.y, cell, cell);
        }
        if (!region.name || cell < 96) continue;
        ctx.save();
        ctx.beginPath(); ctx.rect(corner.x + 7, corner.y, cell - 14, cell); ctx.clip();
        ctx.fillStyle = '#fffdec'; ctx.strokeStyle = '#182624'; ctx.lineWidth = 3;
        const audience = region.online !== false && region.users > 0 ? `${region.users} - ` : '';
        const lines = region.rating ? [region.name, `(${audience}${region.rating})`] : [region.name];
        lines.forEach((line, i) => {
          const x = corner.x + 8, y = corner.y + cell - 8 - 14 * (lines.length - 1 - i);
          ctx.strokeText(line, x, y); ctx.fillText(line, x, y);
        });
        ctx.restore();
      }
    }
    if (annotations.destination) {
      const point = project(annotations.destination.x, annotations.destination.y);
      ctx.strokeStyle = '#3b1517'; ctx.lineWidth = 4;
      ctx.beginPath(); ctx.arc(point.x, point.y, 8, 0, Math.PI * 2);
      for (const [dx, dy] of [[0,1],[0,-1],[1,0],[-1,0]]) {
        ctx.moveTo(point.x + 5 * dx, point.y + 5 * dy);
        ctx.lineTo(point.x + 14 * dx, point.y + 14 * dy);
      }
      ctx.stroke(); ctx.strokeStyle = '#ff7067'; ctx.lineWidth = 2; ctx.stroke();
    }
  }

  const pointers = new Map();
  let press, gesture;
  const pointOf = event => {
    const rect = container.getBoundingClientRect();
    return {x: event.clientX - rect.left, y: event.clientY - rect.top};
  };
  const distance = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
  function fingers() {
    const [a, b] = pointers.values();
    return b ? {point: {x: (a.x + b.x) / 2, y: (a.y + b.y) / 2}, span: Math.max(1, distance(a, b))}
      : {point: a, span: 1};
  }
  function startGesture() {
    const {point, span} = fingers();
    gesture = {anchor: unproject(point), zoom: view.zoom, span};
  }
  container.addEventListener('pointerdown', event => {
    if (event.button !== 0 || pointers.size >= 2) return;
    const point = pointOf(event);
    pointers.set(event.pointerId, point); container.setPointerCapture(event.pointerId);
    container.focus({preventScroll: true}); container.classList.add('dragging');
    press = pointers.size === 1 ? point : null;
    startGesture();
  });
  container.addEventListener('pointermove', event => {
    const point = pointOf(event);
    if (pointers.has(event.pointerId)) {
      pointers.set(event.pointerId, point);
      if (press && distance(point, press) > 4) press = null;
      if (!press) {
        const {point: focus, span} = fingers();
        const zoom = zoomLimit(gesture.zoom + Math.log2(span / gesture.span));
        setView(anchoredView(gesture.anchor, focus, zoom, width, height));
      }
    }
    const world = unproject(point);
    onPointer?.(world.x, world.y);
  });
  function finish(event) {
    if (!pointers.delete(event.pointerId)) return;
    if (event.type === 'pointerup' && press && distance(press, pointOf(event)) <= 4) {
      const world = unproject(pointOf(event)); onClick?.(world.x, world.y);
    }
    press = null;
    if (pointers.size) startGesture();
    else container.classList.remove('dragging');
  }
  for (const name of ['pointerup', 'pointercancel', 'lostpointercapture']) container.addEventListener(name, finish);
  container.addEventListener('wheel', event => {
    event.preventDefault();
    const point = pointOf(event);
    const zoom = zoomLimit(view.zoom + wheelZoomDelta(event, height));
    setView(anchoredView(unproject(point), point, zoom, width, height));
  }, {passive: false});
  container.addEventListener('keydown', event => {
    const step = (event.shiftKey ? 240 : 80) / 2 ** view.zoom;
    const next = {...view};
    switch (event.key) {
      case 'ArrowLeft': next.x -= step; break;
      case 'ArrowRight': next.x += step; break;
      case 'ArrowUp': next.y += step; break;
      case 'ArrowDown': next.y -= step; break;
      case '+': case '=': next.zoom = Math.floor(view.zoom + 1e-6) + 1; break;
      case '-': case '_': next.zoom = Math.ceil(view.zoom - 1e-6) - 1; break;
      default: return;
    }
    event.preventDefault(); setView(next);
  });
  return {
    setCatalog(next) {
      catalog = next; windowKey = null; entries = new Map(); failed = new Set(); snapshot = null;
      setView(view); schedule(true);
    },
    getView: () => ({...view, ...viewBounds(view, container.clientWidth, container.clientHeight)}),
    setView, project, minZoom,
    fit(bounds, {maxZoom = catalog?.maxZoom ?? 4} = {}) {
      setView(fittedView(bounds, container.clientWidth, container.clientHeight, maxZoom));
    },
    setAnnotations(next) { annotations = next; schedule(); }
  };
}
