const MAX_VISIBLE = 128;
const MAX_FETCHES = 4;
const PNG_LIMIT = 32 * 1024;
// A ground shadow longer than this many source pixels is cut short: the light is too low for the flat-ground approximation (ADR 0057).
const MAX_SHADOW_PIXELS = 64;
// Below this elevation (about 3 degrees) the light casts no ground shadow.
const MIN_SUN_UP = 0.05;

/**
 * The light chunk `anXs` of a sprite PNG (ADR 0057), or undefined: the direction toward the light (east, north, up), the shadow's
 * opacity, the tallest height above the object's base in meters and one height byte per pixel, rows north first.
 */
export function readSpriteLight(bytes, columns, rows) {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  for (let at = 8; at + 12 <= bytes.length;) {
    const length = view.getUint32(at);
    if (at + 12 + length > bytes.length) return;
    if (view.getUint32(at + 4) === 0x616e5873) { // 'anXs'
      const data = at + 8;
      if (length !== 10 + columns * rows || bytes[data] !== 1) return;
      const unit = offset => view.getInt16(data + offset) / 32767;
      const sun = [unit(1), unit(3), unit(5)];
      if (Math.hypot(...sun) < .5) return;
      return {sun, shadowAlpha: bytes[data + 7] / 255, heightM: view.getUint16(data + 8) / 100,
        heights: bytes.slice(data + 10, data + 10 + columns * rows)};
    }
    at += 12 + length;
  }
}

/**
 * The ground shadow of a sprite turned `heading` radians clockwise from north, in the sprite's own pixels: a mask of
 * (columns + 2 margin) by (rows + 2 margin), 1 where some surface's shadow falls on flat ground at the object's base, or undefined
 * when the light casts none. Each pixel's top, at its height, throws its shadow away from the light along the ground.
 */
export function groundShadow(light, columns, rows, widthM, heading) {
  const [east, north, up] = light.sun;
  if (up < MIN_SUN_UP || !(light.heightM > 0)) return;
  const density = columns / widthM;
  // Ground offset per meter of height, away from the light, turned into the sprite's axes (u right, v down) and pixels.
  const de = -east / up, dn = -north / up, cos = Math.cos(heading), sin = Math.sin(heading);
  let du = (de * cos - dn * sin) * density, dv = (-de * sin - dn * cos) * density;
  const reach = light.heightM * Math.hypot(du, dv);
  if (reach > MAX_SHADOW_PIXELS) { du *= MAX_SHADOW_PIXELS / reach; dv *= MAX_SHADOW_PIXELS / reach; }
  const margin = Math.ceil(Math.min(reach, MAX_SHADOW_PIXELS)) + 1;
  const size = {columns: columns + 2 * margin, rows: rows + 2 * margin};
  const mask = new Uint8Array(size.columns * size.rows);
  for (let row = 0; row < rows; ++row) {
    for (let column = 0; column < columns; ++column) {
      const height = light.heights[row * columns + column] / 255 * light.heightM;
      if (!(height > 0)) continue;
      const steps = Math.ceil(height * Math.hypot(du, dv) * 2) + 1;
      for (let step = 0; step <= steps; ++step) {
        const along = height * step / steps;
        const x = Math.floor(column + .5 + du * along) + margin, y = Math.floor(row + .5 + dv * along) + margin;
        mask[y * size.columns + x] = 1;
      }
    }
  }
  return {mask, margin, ...size};
}

function shadowCanvas(shadow) {
  const canvas = typeof OffscreenCanvas === 'function' ? new OffscreenCanvas(shadow.columns, shadow.rows)
    : Object.assign(document.createElement('canvas'), {width: shadow.columns, height: shadow.rows});
  const context = canvas.getContext('2d');
  const pixels = context.createImageData(shadow.columns, shadow.rows);
  shadow.mask.forEach((covered, index) => { if (covered) pixels.data[index * 4 + 3] = 255; });
  context.putImageData(pixels, 0, 0);
  return canvas;
}

async function readSprite(response, signal) {
  const number = name => {
    const value = response.headers.get(`X-Anax-${name}`);
    return value === null || value === '' ? NaN : Number(value);
  };
  const width = number('Width-M'), length = number('Height-M');
  const pivotX = number('Pivot-X'), pivotY = number('Pivot-Y');
  if (![width, length, pivotX, pivotY].every(Number.isFinite) || width <= 0 || length <= 0 ||
      response.headers.get('Content-Type') !== 'image/png') return null;
  const reader = response.body.getReader();
  const parts = [];
  let size = 0;
  try {
    for (;;) {
      const {done, value} = await reader.read();
      if (done) break;
      size += value.length;
      if (size > PNG_LIMIT) return null;
      parts.push(value);
    }
  } finally {
    await reader.cancel();
  }
  if (size < 24 || signal.aborted) return null;
  const blob = new Blob(parts, {type: 'image/png'});
  const bytes = new Uint8Array(await blob.arrayBuffer());
  const header = new DataView(bytes.buffer, 0, 24);
  const columns = header.getUint32(16), rows = header.getUint32(20);
  if (header.getUint32(0) !== 0x89504e47 || header.getUint32(4) !== 0x0d0a1a0a ||
      header.getUint32(12) !== 0x49484452 || !columns || columns > 64 || !rows || rows > 64) return null;
  const image = await createImageBitmap(blob);
  if (signal.aborted) { image.close(); return null; }
  const light = readSpriteLight(bytes, columns, rows);
  // The shadow is rebuilt only when the heading moves by a 256th of a turn, the feed's yaw step.
  let cachedStep, cached;
  const shadow = light && (heading => {
    const step = Math.round(heading / (2 * Math.PI) * 256);
    if (step !== cachedStep) {
      cachedStep = step;
      const mask = groundShadow(light, columns, rows, width, step * 2 * Math.PI / 256);
      cached = mask && {canvas: shadowCanvas(mask), margin: mask.margin, alpha: light.shadowAlpha};
    }
    return cached;
  });
  return {image, width, length, pivotX, pivotY, columns, rows, shadow};
}

export function serverSprites(baseUrl) {
  const entries = new Map();
  let visible = new Set(), inFlight = 0;

  async function load(reference, entry, abort) {
    inFlight++;
    try {
      const response = await fetch(`${baseUrl}/${reference}`, {cache: 'no-store', credentials: 'omit', signal: abort.signal});
      if (response.status === 200) {
        entry.sprite = await readSprite(response, abort.signal);
        entry.next = Infinity;
      } else {
        await response.body?.cancel();
        const seconds = Number(response.headers.get('Retry-After')) || 10;
        entry.next = response.status === 404 ? Infinity : performance.now() + Math.max(1, seconds) * 1000;
      }
    } catch {
      entry.next = performance.now() + 10000;
    } finally {
      entry.abort = undefined;
      inFlight--;
    }
  }

  return {
    begin() { visible = new Set(); },
    get(reference) {
      if (visible.size >= MAX_VISIBLE && !visible.has(reference)) return;
      visible.add(reference);
      return entries.get(reference)?.sprite;
    },
    end(now) {
      for (const [reference, entry] of entries) {
        if (visible.has(reference)) continue;
        entry.abort?.abort();
        entry.sprite?.image.close();
        entries.delete(reference);
      }
      for (const reference of visible) {
        if (inFlight >= MAX_FETCHES) break;
        let entry = entries.get(reference);
        if (!entry) entries.set(reference, entry = {next: 0});
        if (entry.abort || entry.next > now) continue;
        entry.abort = new AbortController();
        void load(reference, entry, entry.abort);
      }
    },
    clear() { this.begin(); this.end(0); },
  };
}
