import {BROWSER_MAX_REGIONS, decodeOrientation, decodeRelay, encodeSubscribe, encodeResync, orientationHeadingTurns, orientationValid,
  ProtocolError} from './live-wire.js';

const clamp = (value, min, max) => Math.max(min, Math.min(max, value));
const regionKey = ({grid_x, grid_y}) => grid_x + ',' + grid_y;
export const AvatarRole = Object.freeze({Unknown: 0, Person: 1, Bot: 2});
export const DemoActivityKinds = 7;
export const SpriteFeature = 1;
const CLASSIC_PEOPLE_REFRESH_MS = 60_000;
class RegionError extends Error {}
function requireRegion(condition) { if (!condition) throw new RegionError(); }
function countLimit(condition) { if (!condition) throw new ProtocolError(1008, 'Count limit'); }

function quality(p) {
  requireRegion(p && p.frame_interval_ms >= 100 && p.frame_interval_ms <= 10000 &&
    p.frames_per_message >= 1 && p.frames_per_message <= 10 && [1, 2].includes(p.layout) &&
    p.kinds <= 15 && (p.kinds || p.paused) && [0, 16, 32, 64].includes(p.aggregate_cell_m));
  if (p.paused) return 6;
  if (p.aggregate_cell_m) return 5;
  if (p.kinds !== 15) return 4;
  if (p.frame_interval_ms > 200) return 3;
  if (p.layout === 2) return 2;
  return p.frames_per_message > 1 ? 1 : 0;
}

const marked = color => color >= 0x1000000 && color <= 0x1ffffff;
function validateState(s, old) {
  const p = s.particles;
  requireRegion(s.kind >= 1 && s.kind <= 4 && s.size_class <= 7 && (!s.color || marked(s.color)));
  requireRegion(s.avatar_role <= AvatarRole.Bot && (s.kind === 1 || s.avatar_role === AvatarRole.Unknown));
  if (s.kind === 1) requireRegion(!p && !s.size_class && !s.color);
  if (s.kind === 4) requireRegion(p);
  if (p) requireRegion(p.count >= 1 && p.count <= 65535 && marked(p.color) &&
    p.alpha >= 64 && p.alpha <= 255 && p.size_cm >= 1 && p.size_cm <= 400);
  if (old) requireRegion((old.kind === 1) === (s.kind === 1));
  if (s.sprite_reference) requireRegion((s.kind === 2 || s.kind === 3) &&
    /^[A-Za-z0-9_-]{16,64}$/.test(s.sprite_reference) &&
    s.footprint_width_cm > 0 && s.footprint_height_cm > 0);
  else requireRegion(!s.footprint_width_cm && !s.footprint_height_cm);
}

function applyDots(r, f, p, mask) {
  const snapshot = f.kind === 1;
  requireRegion(!p.aggregate_cell_m && !f.aggregate);
  const newEpoch = f.epoch === r.epoch + 1;
  if (!snapshot || !newEpoch) {
    requireRegion(f.epoch === r.epoch && r.mode === 'dots' && p.layout === r.layout);
  }
  const oldSet = r.live;
  if (snapshot) r.live = new Map();
  let lastIndex = 0;
  for (const s of f.states) {
    const i = s.index;
    requireRegion(i > lastIndex && i <= 65535);
    lastIndex = i;
    const old = oldSet.get(i);
    if (s.op === 4) {
      requireRegion(!snapshot && old && !s.kind && !s.size_class && !s.color && !s.particles && !s.avatar_role);
      requireRegion(!s.sprite_reference && !s.footprint_width_cm && !s.footprint_height_cm);
      r.live.delete(i);
      r.people?.dots.delete(i);
      continue;
    }
    if (snapshot) requireRegion(s.op === 1);
    else requireRegion((s.op === 1 && !old) || (s.op === 2 && old));
    const previous = newEpoch ? undefined : old;
    validateState(s, previous);
    const entity = {kind: s.kind, avatarRole: s.avatar_role, samples: previous?.samples || []};
    if (s.sprite_reference) {
      // The heading arrives in an orientation record (below); one already held for this entity carries over a state change.
      const prior = previous?.sprite;
      entity.sprite = {reference: s.sprite_reference, width: s.footprint_width_cm / 100, length: s.footprint_height_cm / 100,
        yaw: prior?.yaw, previousYaw: prior?.yaw ? prior.previousYaw : undefined};
    }
    r.live.set(i, entity);
  }
  if (snapshot && r.people?.epoch === f.epoch) {
    for (const index of r.people.dots.keys()) {
      if (!r.live.has(index)) r.people.dots.delete(index);
    }
  }
  const bytes = f.motion || new Uint8Array();
  const full = p.layout === 1, stride = full ? 11 : 7;
  countLimit(Math.floor(bytes.length / stride) <= 4096);
  requireRegion(bytes.length % stride === 0 && (!snapshot || bytes.length / stride === f.states.length));
  const data = new DataView(bytes.buffer, bytes.byteOffset, bytes.length);
  lastIndex = 0;
  for (let pos = 0; pos < bytes.length; pos += stride) {
    const index = data.getUint16(pos, true);
    const entity = r.live.get(index);
    requireRegion(index > lastIndex && entity);
    lastIndex = index;
    const x = full ? (data.getUint16(pos + 2, true) + .5) / 256 : data.getUint8(pos + 2) + .5;
    const y = full ? (data.getUint16(pos + 4, true) + .5) / 256 : data.getUint8(pos + 3) + .5;
    const vx = full ? data.getInt8(pos + 8) / 4 : data.getInt8(pos + 5);
    const vy = full ? data.getInt8(pos + 9) / 4 : data.getInt8(pos + 6);
    const samples = entity.samples;
    const prev = samples.at(-1);
    // Deltas omit unchanged records. Anchor at the last known frame before motion resumed.
    if (prev && prev.t < r.t) samples.push({...prev, t: r.t});
    samples.push({x, y, vx, vy, t: f.t_ms});
    // Keep enough positions for a full batch plus its preceding endpoint.
    if (samples.length > 12) samples.splice(0, samples.length - 12);
  }
  // Orientation records: one per entity whose state names an appearance in a snapshot, afterwards the entities whose orientation changed
  // and any that gained an appearance. The heading is kept in 1/256 turns, interpolated the short way between updates.
  const orientation = f.orientation || new Uint8Array();
  countLimit(Math.floor(orientation.length / 5) <= 4096);
  requireRegion(orientation.length % 5 === 0);
  const turns = new DataView(orientation.buffer, orientation.byteOffset, orientation.length);
  lastIndex = 0;
  let records = 0;
  for (let pos = 0; pos < orientation.length; pos += 5, records++) {
    const index = turns.getUint16(pos, true);
    const code = turns.getUint16(pos + 2, true) | (turns.getUint8(pos + 4) << 16);
    const entity = r.live.get(index);
    requireRegion(index > lastIndex && entity?.sprite && orientationValid(code));
    lastIndex = index;
    const sprite = entity.sprite;
    const yaw = {value: orientationHeadingTurns(decodeOrientation(code)) * 256, time: f.t_ms};
    sprite.previousYaw = sprite.yaw || yaw;
    sprite.yaw = yaw;
  }
  let sprites = 0;
  for (const e of r.live.values()) if (e.sprite) { sprites++; requireRegion(e.sprite.yaw); }
  requireRegion(!snapshot || records === sprites);
  countLimit(r.live.size <= 4096);
  for (const e of r.live.values()) requireRegion(e.samples.length && (mask & (1 << (e.kind - 1))));
  r.cells = [];
  r.mode = 'dots';
  r.layout = p.layout;
}

function applyAggregate(r, f, p, mask) {
  const size = p.aggregate_cell_m, n = 256 / size, area = n * n;
  requireRegion(size && f.epoch === (r.epoch || 1) && !f.motion && !f.states.length &&
    f.aggregate?.length === 4 * area);
  const cells = [];
  for (let i = 0; i < area; i++) {
    const counts = [0, 1, 2, 3].map(k => f.aggregate[k * area + i]);
    requireRegion(counts.every((c, k) => !c || (mask & (1 << k))));
    if (counts.some(Boolean)) cells.push({x: (i % n) * size, y: Math.floor(i / n) * size, size, counts});
  }
  r.live.clear();
  r.people = undefined;
  r.cells = cells;
  r.mode = 'aggregate';
}

function fresh(stream) {
  return {stream, level: 0, status: 0, seq: 0n, epoch: 0, t: 0n, live: new Map(), cells: []};
}

function applyUpdate(r, u, now, ownKinds) {
  const p = u.params, frames = u.frames;
  requireRegion(u.stream && u.stream === r.stream && u.level === quality(p) && u.status <= 1);
  requireRegion(frames.length <= p.frames_per_message && (!frames.length || (!u.status && !p.paused)));
  const previous = r.params;
  if (!frames.length && !p.paused && previous) {
    requireRegion(!previous.paused && !!previous.aggregate_cell_m === !!p.aggregate_cell_m &&
      previous.kinds === p.kinds && previous.layout === p.layout);
  }
  if (p.paused) {
    r.live.clear();
    r.people = undefined;
    r.cells = [];
    r.mode = 'paused';
  }
  for (const f of frames) {
    requireRegion(f.frame_seq === r.seq + 1n && (r.seq ? f.t_ms > r.t : f.t_ms === 0n) &&
      f.epoch >= 1 && f.kind <= 2);
    if (f.kind === 2) applyAggregate(r, f, p, p.kinds & ownKinds);
    else applyDots(r, f, p, p.kinds & ownKinds);
    r.seq = f.frame_seq;
    r.epoch = f.epoch;
    r.t = f.t_ms;
    r.received = now;
  }
  if (u.status && !r.status) r.frozenAt = now;
  r.status = u.status;
  r.level = u.level;
  r.params = p;
}

export class SubscriberModel {
  regions = new Map();
  welcome = null;
  ownKinds = 15;

  receive(m, now) {
    if (!this.welcome) {
      if (!m.welcome || m.gone.length || m.regions.length) throw new ProtocolError(4000, 'Expected welcome');
      this.welcome = m.welcome;
      return [];
    }
    if (m.welcome) throw new ProtocolError(4000, 'Repeated welcome');
    for (const list of [m.gone, m.regions]) {
      if (new Set(list.map(regionKey)).size !== list.length) throw new ProtocolError(4000, 'Repeated region');
    }
    const keys = new Set(this.regions.keys());
    for (const g of m.gone) keys.delete(regionKey(g));
    for (const u of m.regions) keys.add(regionKey(u));
    countLimit(keys.size <= Math.min(this.welcome.max_regions || BROWSER_MAX_REGIONS, BROWSER_MAX_REGIONS));
    for (const g of m.gone) this.regions.delete(regionKey(g));
    const resync = [];
    for (const u of m.regions) {
      const key = regionKey(u);
      let r = this.regions.get(key);
      if (r?.discarded && u.stream <= r.stream) continue;
      if (!r || u.stream > r.stream) r = fresh(u.stream);
      try { applyUpdate(r, u, now, this.ownKinds || 15); }
      catch (error) {
        if (!(error instanceof RegionError)) throw error;
        r = {...fresh(r.stream), discarded: true, status: r.status, level: r.level};
        resync.push(u);
      }
      this.regions.set(key, r);
    }
    return resync;
  }

  classicPeople(now) {
    const regions = [];
    for (const [key, region] of this.regions) {
      if (region.mode !== 'dots' || region.status) continue;
      if (region.people?.epoch !== region.epoch || now >= region.people.refreshAt) {
        const dots = new Map();
        for (const [index, entity] of region.live) {
          if (entity.kind !== 1) continue;
          const point = entity.samples.at(-1);
          dots.set(index, {x: Math.floor(point.x), y: Math.floor(point.y)});
        }
        region.people = {epoch: region.epoch, refreshAt: now + CLASSIC_PEOPLE_REFRESH_MS, dots};
      }
      const [x, y] = key.split(',').map(Number);
      regions.push({x, y, dots: region.people.dots.values()});
    }
    return regions;
  }

  scene(now) {
    const regions = [];
    for (const [key, r] of this.regions) {
      if (r.discarded) continue;
      const [x, y] = key.split(',').map(Number);
      const dots = [];
      // Relative times keep uint64 stream clocks exact. Hold at the newest sample.
      const target = (r.status ? r.frozenAt : now) - r.received -
        r.params.frame_interval_ms * r.params.frames_per_message;
      for (const e of r.live.values()) {
        const points = e.samples;
        let a = points[0], b = a;
        for (const point of points) {
          b = point;
          if (Number(point.t - r.t) >= target) break;
          a = point;
        }
        const fraction = a === b ? 0 : clamp((target - Number(a.t - r.t)) / Number(b.t - a.t), 0, 1);
        const dot = {kind: e.kind, avatarRole: e.avatarRole,
          x: a.x + (b.x - a.x) * fraction, y: a.y + (b.y - a.y) * fraction};
        if (e.kind === 2 || e.kind === 3) {
          const vx = a.vx + (b.vx - a.vx) * fraction, vy = a.vy + (b.vy - a.vy) * fraction;
          if (vx || vy) dot.heading = Math.atan2(vx, vy);
          if (e.sprite && !r.status) {
            const {reference, width, length, yaw, previousYaw} = e.sprite;
            const rotation = ((yaw.value - previousYaw.value + 384) % 256) - 128;
            const yawFraction = yaw.time === previousYaw.time ? 1 :
              clamp((target - Number(previousYaw.time - r.t)) / Number(yaw.time - previousYaw.time), 0, 1);
            dot.heading = (previousYaw.value + rotation * yawFraction) * Math.PI / 128;
            dot.sprite = {reference, width, length};
          }
        }
        dots.push(dot);
      }
      regions.push({x, y, level: r.level, stale: !!r.status, dots, cells: r.cells});
    }
    return regions;
  }
}

export function viewportSubscription(view, limit) {
  if (!view || limit < 1) return null;
  const {west, south, east, north, zoom} = view;
  if (![west, south, east, north, zoom].every(Number.isFinite) || east <= west || north <= south) return null;
  // West/south inclusive, east/north exclusive, clamped to uint32 grid coordinates.
  const region = v => clamp(v, 0, 0xffffffff);
  for (let z = clamp(1 - Math.round(zoom), 1, 8); z <= 8; z++) {
    const step = 2 ** (z - 1);
    const tile = value => Math.floor(region(value) / step);
    let x = tile(Math.floor(west / 256)), y = tile(Math.floor(south / 256));
    let w = tile(Math.ceil(east / 256) - 1) - x + 1, h = tile(Math.ceil(north / 256) - 1) - y + 1;
    if (w * h > limit) {
      if (z < 8) continue;
      // Even the coarsest level cannot cover the screen. Retain a centered rectangle.
      const width = clamp(Math.floor(Math.sqrt(limit * w / h)), 1, Math.min(w, limit));
      const height = Math.min(h, Math.floor(limit / width));
      x = clamp(tile(Math.floor((view.x ?? (west + east) / 2) / 256)) - Math.floor(width / 2), x, x + w - width);
      y = clamp(tile(Math.floor((view.y ?? (south + north) / 2) / 256)) - Math.floor(height / 2), y, y + h - height);
      w = width; h = height;
    }
    return {zoom: z, tile_x_min: x * step, tile_y_min: y * step,
      tile_x_max: (x + w - 1) * step, tile_y_max: (y + h - 1) * step};
  }
}

export function createSubscriber({url, kinds = 0, features = 0, onStatus = () => {}, onChange = () => {}}) {
  let socket, viewport, closed = false, backoff = 1000, openedAt, retry, flushTimer, deadline;
  let model = new SubscriberModel(), lastSubscribe, lastSubscribeAt = -Infinity;
  const pending = new Map(), resyncSent = new Map();

  function reset() {
    clearTimeout(deadline);
    clearTimeout(flushTimer);
    lastSubscribeAt = -Infinity;
    lastSubscribe = undefined;
    pending.clear();
    resyncSent.clear();
    model = new SubscriberModel();
    onChange();
  }

  function flush() {
    clearTimeout(flushTimer);
    if (!model.welcome || socket?.readyState !== WebSocket.OPEN) return;
    const now = performance.now();
    let next = Infinity;
    const sub = viewportSubscription(viewport, model.welcome.max_tiles);
    const key = JSON.stringify(sub);
    if (sub && key !== lastSubscribe) {
      if (now >= lastSubscribeAt + 250) {
        socket.send(encodeSubscribe({...sub, kinds, features}));
        model.ownKinds = kinds || 15;
        if (!lastSubscribe) onStatus('Live');
        lastSubscribe = key;
        lastSubscribeAt = now;
        clearTimeout(deadline);
      } else next = lastSubscribeAt + 250;
    }
    for (const [key, timestamp] of resyncSent) {
      if (timestamp + 1000 <= now) resyncSent.delete(key);
    }
    for (const [key, u] of pending) {
      if (!model.regions.get(key)?.discarded) { pending.delete(key); continue; }
      if (resyncSent.has(key)) { next = Math.min(next, resyncSent.get(key) + 1000); continue; }
      socket.send(encodeResync(u));
      resyncSent.set(key, now);
      pending.delete(key);
    }
    if (next < Infinity) flushTimer = setTimeout(flush, Math.ceil(next - now));
  }

  function reconnect() {
    onStatus('Disconnected');
    if (closed || document.hidden) return;
    retry = setTimeout(connect, backoff * (.5 + Math.random()));
    backoff = Math.min(60000, backoff * 2);
  }

  function disconnect(code = 1000, reason = '', shouldRetry = false) {
    const old = socket;
    socket = null;
    clearTimeout(retry);
    retry = undefined;
    if (old) {
      if (openedAt != null && performance.now() - openedAt >= 60000) backoff = 1000;
      openedAt = undefined;
      // The browser permits scripts to send only 1000 or application codes (3000..4999).
      old.close(code === 1000 || code >= 3000 ? code : 4000, code + ' ' + reason);
    }
    reset();
    if (shouldRetry) reconnect();
  }

  function connect() {
    retry = undefined;
    if (closed || document.hidden || socket || !viewport) return;
    onStatus('Connecting');
    let ws;
    try { ws = new WebSocket(url, 'anax-live.v1'); } catch { reconnect(); return; }
    socket = ws;
    ws.binaryType = 'arraybuffer';
    ws.onopen = () => {
      if (socket !== ws) return;
      openedAt = performance.now();
      if (ws.protocol !== 'anax-live.v1' || ws.extensions) {
        disconnect(1002, 'Invalid WebSocket negotiation', true);
        return;
      }
      deadline = setTimeout(() => disconnect(4003, 'Subscription timeout', true), 10000);
    };
    ws.onmessage = event => {
      if (socket !== ws) return;
      try {
        if (!(event.data instanceof ArrayBuffer)) throw new ProtocolError(1003, 'Expected binary');
        const resync = model.receive(decodeRelay(event.data, model.welcome?.max_regions), performance.now());
        for (const u of resync) pending.set(regionKey(u), u);
        flush();
        onChange();
      } catch (error) {
        disconnect(error.code || 4000, error instanceof ProtocolError ? error.message : 'Invalid update', true);
      }
    };
    ws.onclose = () => { if (socket === ws) disconnect(1000, '', true); };
  }

  function visibility() {
    if (document.hidden) { disconnect(); onStatus('Hidden'); }
    else connect();
  }
  document.addEventListener('visibilitychange', visibility);
  return {
    setViewport(view) {
      viewport = view;
      if (!socket && !retry) connect();
      flush();
    },
    scene(now = performance.now()) { return model.scene(now); },
    classicPeople(now = performance.now()) { return model.classicPeople(now); },
    close() {
      closed = true;
      document.removeEventListener('visibilitychange', visibility);
      disconnect();
      onStatus('Disconnected');
    },
  };
}
