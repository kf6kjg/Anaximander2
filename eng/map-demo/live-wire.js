// The browser needs only the public leg of live-map.proto.
const schemas = {
  relay: 'welcome:welcome gone:*gone regions:*region',
  welcome: 'minor_version features:u64 max_tiles max_regions',
  gone: 'grid_x grid_y reason',
  region: 'grid_x grid_y stream status level params:params frames:*frame',
  params: 'frame_interval_ms frames_per_message layout kinds aggregate_cell_m paused',
  frame: 'frame_seq:u64 t_ms:u64 kind epoch states:*state motion:bytes aggregate:bytes orientation:bytes',
  state: 'index op kind size_class color particles:particles avatar_role sprite_reference:token - - - footprint_width_cm footprint_height_cm',
  particles: 'count color alpha size_cm',
};
for (const [key, spec] of Object.entries(schemas)) {
  schemas[key] = spec.split(' ').map(field => field.split(':'));
}

// Orientation codes (protocol.md, "Orientation records"): 24 bits, the index of the dropped component of a unit quaternion (x, y, z, w)
// and the other three in 7-bit steps of 1 / (63 sqrt 2). Bit 23 is reserved and a component never stores 127.
const ORIENTATION_SCALE = 63 * Math.SQRT2;

export function orientationValid(code) {
  return Number.isInteger(code) && code >= 0 && code <= 0x7fffff &&
    ((code >> 2) & 127) <= 126 && ((code >> 9) & 127) <= 126 && ((code >> 16) & 127) <= 126;
}

/** The unit quaternion [x, y, z, w] of a valid code, its dropped component nonnegative. */
export function decodeOrientation(code) {
  const largest = code & 3, q = [0, 0, 0, 0];
  let sum = 0, shift = 2;
  for (let i = 0; i < 4; i++) {
    if (i === largest) continue;
    q[i] = (((code >> shift) & 127) - 63) / ORIENTATION_SCALE;
    sum += q[i] * q[i];
    shift += 7;
  }
  q[largest] = Math.sqrt(Math.max(0, 1 - sum));
  const length = Math.hypot(...q);
  return q.map(v => v / length);
}

/** The code of a rotation, as a producer quantizes it (used by tests; a browser only decodes). */
export function encodeOrientation(x, y, z, w) {
  const c = [x, y, z, w];
  const length = Math.hypot(...c);
  if (!c.every(Number.isFinite) || !(length >= 1e-6)) return 3 | (63 << 2) | (63 << 9) | (63 << 16);
  let largest = 0;
  for (let i = 0; i < 4; i++) { c[i] /= length; if (Math.abs(c[i]) > Math.abs(c[largest])) largest = i; }
  const sign = c[largest] < 0 ? -1 : 1;
  let code = largest, shift = 2;
  for (let i = 0; i < 4; i++) {
    if (i === largest) continue;
    code |= (Math.min(63, Math.max(-63, Math.floor(sign * c[i] * ORIENTATION_SCALE + .5))) + 63) << shift;
    shift += 7;
  }
  return code;
}

/**
 * The heading a top-down map draws, in turns clockwise from north: the horizontal direction of the rotated +X axis (a vehicle's front), or
 * of the rotated +Y axis when +X points within about 6 degrees of straight up or down. Identity is 0.
 */
export function orientationHeadingTurns([x, y, z, w]) {
  const ax = 1 - 2 * (y * y + z * z), ay = 2 * (x * y + w * z);
  const counterclockwise = Math.hypot(ax, ay) >= .1 ? Math.atan2(ay, ax) :
    Math.atan2(1 - 2 * (x * x + z * z), 2 * (x * y - w * z)) - Math.PI / 2;
  const turns = -counterclockwise / (2 * Math.PI);
  return turns - Math.floor(turns);
}

export class ProtocolError extends Error {
  constructor(code, reason) { super(reason); this.code = code; }
}

function malformed() { throw new ProtocolError(1007, 'Malformed protobuf'); }

class Reader {
  constructor(bytes) { this.bytes = bytes; this.pos = 0; }
  take(n) {
    if (n > this.bytes.length - this.pos) malformed();
    const start = this.pos;
    this.pos += n;
    return this.bytes.subarray(start, this.pos);
  }
  varint() {
    let value = 0n;
    for (let i = 0; i < 10; i++) {
      const b = this.bytes[this.pos++];
      if (b === undefined || (i === 9 && b > 1)) malformed();
      value |= BigInt(b & 127) << BigInt(7 * i);
      if (b < 128) return value;
    }
    malformed();
  }
  tag() {
    const raw = this.varint();
    if (raw < 8n || raw > 0xffffffffn) malformed();
    return [Number(raw >> 3n), Number(raw & 7n)];
  }
  number(wire) {
    if (wire === 0) return this.varint();
    if (wire !== 1 && wire !== 5) malformed();
    const bytes = this.take(wire === 1 ? 8 : 4);
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.length);
    return wire === 1 ? view.getBigUint64(0, true) : BigInt(view.getUint32(0, true));
  }
  skip(field, wire) {
    const groups = [];
    for (;;) {
      if (wire === 3) groups.push(field);
      else if (wire === 4) { if (groups.pop() !== field) malformed(); }
      else if (wire === 2) this.take(Number(this.varint()));
      else this.number(wire);
      if (!groups.length) return;
      [field, wire] = this.tag();
    }
  }
}

function message(reader, schema, maxRegions, merged) {
  const fields = schemas[schema];
  const result = merged || Object.fromEntries(fields.map(([name, type]) =>
    [name, !type ? 0 : type === 'u64' ? 0n : type.startsWith('*') ? [] : undefined]));
  while (reader.pos < reader.bytes.length) {
    const [field, wire] = reader.tag();
    const entry = fields[field - 1];
    if (!entry || entry[0] === '-') { reader.skip(field, wire); continue; }
    const [name, type] = entry;
    if (!type || type === 'u64') {
      const n = reader.number(wire);
      if (type !== 'u64' && n > 0xffffffffn) malformed();
      result[name] = type === 'u64' ? n : Number(n);
      continue;
    }
    if (wire !== 2) malformed();
    const payload = reader.take(Number(reader.varint()));
    if (type === 'bytes') result[name] = payload;
    else if (type === 'token') result[name] = payload.length <= 64 ? String.fromCharCode(...payload) : '!';
    else if (type.startsWith('*')) {
      const list = result[name];
      if ((name === 'states' && list.length >= 4096) ||
          ((name === 'regions' || name === 'gone') && list.length >= maxRegions))
        throw new ProtocolError(1008, 'Repeated field count exceeds the subscriber limit');
      if (name === 'frames' && list.length >= 10) {
        // Keep one overflow slot so the model rejects just this region and asks for resync.
        list.length = 11;
      } else list.push(message(new Reader(payload), type.slice(1), maxRegions));
    } else result[name] = message(new Reader(payload), type, maxRegions, result[name]);
  }
  return result;
}

export const BROWSER_MAX_REGIONS = 4096;

export function decodeRelay(bytes, maxRegions = BROWSER_MAX_REGIONS) {
  if (bytes.byteLength > 1048576) throw new ProtocolError(1009, 'Message too large');
  return message(new Reader(bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes)), 'relay',
    Math.min(maxRegions || BROWSER_MAX_REGIONS, BROWSER_MAX_REGIONS));
}

function varint(value) {
  let n = BigInt(value);
  const bytes = [];
  while (n >= 128n) { bytes.push(Number(n & 127n) + 128); n >>= 7n; }
  bytes.push(Number(n));
  return bytes;
}

function envelope(field, values) {
  const body = [];
  values.forEach((value, i) => { if (value) body.push(8 * (i + 1), ...varint(value)); });
  return Uint8Array.from([field * 8 + 2, ...varint(body.length), ...body]);
}

export function encodeSubscribe({zoom, tile_x_min, tile_y_min, tile_x_max, tile_y_max, kinds, features}) {
  return envelope(1, [0, zoom, tile_x_min, tile_y_min, tile_x_max, tile_y_max, kinds, features]);
}
export function encodeResync({grid_x, grid_y}) { return envelope(2, [grid_x, grid_y]); }
