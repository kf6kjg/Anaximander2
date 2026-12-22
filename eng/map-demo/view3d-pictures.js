// The tiles' pictures (ADR 0095): decoded away from the page's thread and uploaded a strip at a time, before their tile is shown. A picture used as an image
// element is decoded and copied on the page's thread at its first draw, every picture of a tile in one frame.
//
// The glTF loader gets a texture that knows its size and nothing else (`loader`), so the page can prepare the model at once. `upload(root)` then decodes the
// model's pictures, a few at a time (a heavy tile's hold a gigabyte decoded), copies them to the card within a share of each frame, and lets each decoded
// picture go. What is drawn is the same, bit for bit: no colour conversion, no premultiplied alpha, rows as they are in the file. Where the browser cannot
// decode like that, an image element does it, as before, one picture a frame.
//
// A KTX2 picture (ADR 0096) goes the same way: workers make the card's own blocks of it (view3d-ktx2.js), all its mip levels with it, and those are copied in strips.
// It is never unpacked, unless the card has no block format at all; then it is plain RGBA, and weighs what that weighs.
//
// A lost context takes the pictures with it, and the page has let them go: it then loads its tileset again (view3d-page.js).
import {chooseTarget, createTranscoder, emptyLevels, ktx2Header, levelStrips} from './view3d-ktx2.js';
import {preserveCoverage} from './view3d-plants.js';

/** The time a frame gives to uploads (ms), and the most texels it sends: the card's process works on them after the page's thread is done. */
export const FRAME_MS = 6, FRAME_TEXELS = 1.5 * 1024 * 1024;
/** The texels of one strip: 2 MiB at four bytes, about 2 ms. */
export const STRIP_TEXELS = 512 * 1024;
/** The bytes of a texel, in which the two limits above count a block-compressed picture's bytes. */
const TEXEL_BYTES = 4;
/** Pictures decoded at a time. */
export const DECODERS = 3;
/**
 * Frames of uploads the GPU process may be behind before the page sends more: a full transfer buffer (16 MiB in Chrome) blocks the page's thread. BUSY while
 * shader programs are made or new, when the process may stop for a second at any moment.
 */
export const BEHIND = 2, BUSY = 1;
/** After this long without an answer (ms) uploads go on regardless: a browser whose fences say nothing. */
export const PATIENCE_MS = 10000;

const OPTIONS = {premultiplyAlpha: 'none', colorSpaceConversion: 'none'};
/**
 * The options `createImageBitmap` is to be called with, or null where it is missing or does not know one of them: it reads the members it knows, so a member
 * nobody reads would be ignored and the pixels could differ.
 */
export function bitmapOptions(make = globalThis.createImageBitmap) {
  if (typeof make !== 'function') return null;
  const read = new Set(), probe = {};
  for (const [name, value] of Object.entries(OPTIONS)) Object.defineProperty(probe, name, {enumerable: true, get() { read.add(name); return value; }});
  try {
    make(new Blob([]), probe)?.then?.(bitmap => bitmap?.close?.(), () => {}); // an empty picture: refused
  } catch {
    return null;
  }
  return read.size === Object.keys(OPTIONS).length ? OPTIONS : null;
}

// A PNG of one column and two rows, both see-through: (200, 100, 50, 2) over (10, 220, 90, 128).
const SAMPLE = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAACCAYAAACZgbYnAAAAEklEQVR42mM4kWLExMB1J6oBAA+MAyFYhLLMAAAAAElFTkSuQmCC', SAMPLE_ROWS = [[200, 100, 50, 2], [10, 220, 90, 128]];
/**
 * Whether a picture decoded with `options` and uploaded a row at a time arrives as its file has it, tried on SAMPLE: a browser that premultiplies all the same,
 * or that takes no part of a bitmap (UNPACK_SKIP_ROWS), says so nowhere. On a small context of its own: the page's renderer keeps its own idea of its context's
 * state (three.js's `resetState` forgets that its depth is reversed, for one), which this must not disturb.
 */
export async function bitmapsExact(options, canvas = document.createElement('canvas')) {
  const gl = canvas.getContext('webgl2');
  if (!gl) return false;
  try {
    const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob(SAMPLE), c => c.charCodeAt(0))], {type: 'image/png'}), options);
    const texture = gl.createTexture(), buffer = gl.createFramebuffer(), pixel = new Uint8Array(4), rows = [];
    gl.bindTexture(gl.TEXTURE_2D, texture);
    gl.texStorage2D(gl.TEXTURE_2D, 1, gl.RGBA8, 1, 1);
    gl.bindFramebuffer(gl.FRAMEBUFFER, buffer);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, texture, 0);
    for (const row of [1, 0]) {
      gl.pixelStorei(gl.UNPACK_SKIP_ROWS, row);
      gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, bitmap);
      gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);
      rows[row] = [...pixel];
    }
    bitmap.close();
    return String(rows) === String(SAMPLE_ROWS);
  } catch {
    return false;
  } finally {
    gl.getExtension('WEBGL_lose_context')?.loseContext();
  }
}

/** The size and type a PNG, JPEG or KTX2 file states (and the last's `levels`), or null for anything else. */
export function pictureHeader(bytes) {
  if (bytes[0] === 0xab) return ktx2Header(bytes);
  const u16 = i => bytes[i] << 8 | bytes[i + 1];
  if (bytes.length > 24 && bytes[0] === 0x89 && u16(1) === 0x504e) return {type: 'image/png', width: u16(16) * 65536 + u16(18), height: u16(20) * 65536 + u16(22)};
  if (bytes.length < 4 || u16(0) !== 0xffd8) return null;
  for (let i = 2; i + 9 < bytes.length;) {
    if (bytes[i] !== 0xff) return null;
    const marker = bytes[i + 1];
    if (marker === 0xff) { i++; continue; }
    // A frame header (SOF0 to SOF15, but for the tables and extensions that share the range).
    if (marker >= 0xc0 && marker <= 0xcf && ![0xc4, 0xc8, 0xcc].includes(marker)) return {type: 'image/jpeg', width: u16(i + 7), height: u16(i + 5)};
    i += 2 + u16(i + 2);
  }
  return null;
}

/** The textures a model draws with: its materials', and the ones its structural metadata names. */
export function texturesOf(root) {
  const found = new Set();
  root.traverse(mesh => {
    for (const material of Array.isArray(mesh.material) ? mesh.material : mesh.material ? [mesh.material] : []) {
      for (const value of Object.values(material)) if (value?.isTexture) found.add(value);
    }
    for (const texture of [...mesh.userData?.structuralMetadata?.textures ?? [], ...mesh.userData?.meshFeatures?.textures ?? []]) if (texture?.isTexture) found.add(texture);
  });
  return found;
}

/**
 * The strips [first row, rows] a picture is copied in. Whole for one that is small enough.
 */
export function stripsOf(width, height, texels = STRIP_TEXELS) {
  const rows = Math.max(1, Math.floor(texels / width)), strips = [];
  for (let y = 0; y < height; y += rows) strips.push([y, Math.min(rows, height - y)]);
  return strips;
}

/** Decodes by an image element (the fallback, and what `createImageBitmap` refuses). */
async function decodeByElement(blob) {
  const image = new Image(), url = URL.createObjectURL(blob);
  try {
    image.src = url;
    await image.decode();
    return image;
  } finally {
    URL.revokeObjectURL(url);
  }
}

/**
 * The pictures' controller. `worked()` is called on every frame that uploaded something, and `busy()` says whether shader programs are made or new. The rest are the browser's, passed in by tests: `options` of
 * bitmapOptions, `exact()` of bitmapsExact, `decode(blob, options)`, `decodeWhole(blob)`, `frame(run)` and `now()`. `unavailable(reason)` is called once when KTX2
 * pictures cannot be read at all, and `transcoder` is view3d-ktx2.js's.
 */
export function createPictures({THREE, renderer, worked = () => {}, busy = () => false, options: supported = bitmapOptions(), exact = () => bitmapsExact(supported), decode = (blob, how) => createImageBitmap(blob, how), decodeWhole = decodeByElement,
  frame = run => requestAnimationFrame(run), now = () => performance.now(), unavailable = () => {}, transcoder = createTranscoder({unavailable})}) {
  const files = new WeakMap(); // a texture's source -> its file, until it is decoded
  const waiting = [], steps = [], fences = [];
  // The options until it has shown that the browser does not keep to them; tried at once, while the GPU process has nothing else to do.
  let options = supported;
  const checked = options ? exact().then(ok => { if (!ok) { options = null; console.info('3D pictures are decoded by image elements: this browser does not give bitmaps exactly.'); } }) : null;
  let decoding = 0, running = false, uploaded = 0, open = 0, format = null, compressed = 0;
  /** The block format a KTX2 picture becomes on this card, and the one each source was given. */
  const targets = new WeakMap(), targetFor = alpha => chooseTarget(name => renderer.extensions.has(name), alpha);

  const loader = {
    // The glTF loader hands a loader with this mark the picture's bytes; any other gets a blob: address, which the page's policy lets only an image element read.
    isKTX2Loader: true,
    parse(buffer, done, failed) {
      const bytes = new Uint8Array(buffer), header = pictureHeader(bytes);
      if (!header || !(header.width > 0 && header.height > 0)) { failed(new Error('not a PNG, JPEG or KTX2 picture')); return; }
      const target = header.levels ? targetFor(header.alpha) : null;
      const texture = target ? new THREE.CompressedTexture(emptyLevels(header), header.width, header.height, THREE[target.format], THREE.UnsignedByteType)
        : new THREE.Texture({width: header.width, height: header.height});
      if (target) { targets.set(texture.source, target); format ??= target.name; }
      texture.source.dataReady = false;
      texture.needsUpdate = true;
      files.set(texture.source, new Blob([bytes], {type: header.type}));
      done(texture);
    },
    load(url, done, progress, failed) { return new THREE.TextureLoader().load(url, done, progress, failed); },
  };

  const mipped = texture => texture.generateMipmaps && texture.minFilter !== THREE.NearestFilter && texture.minFilter !== THREE.LinearFilter;
  const formatOf = texture => { const gl = renderer.getContext(); return new Map([[THREE.RGBAFormat, gl.RGBA], [THREE.RGFormat, gl.RG], [THREE.RedFormat, gl.RED]]).get(texture.format); };

  /** Copy a KTX2 picture's levels to every texture that shows it, as `copy` below does a decoded one. */
  function* copyLevels({source, textures}, levels) {
    const gl = renderer.getContext(), state = renderer.state, format = targets.get(source), handles = new Set();
    for (const texture of textures) {
      renderer.initTexture(texture); // its storage, with every level
      const handle = renderer.properties.get(texture).__webglTexture;
      if (handle) handles.add(handle);
    }
    for (const handle of handles) {
      let sent = 0;
      for (const [k, level] of levels.entries()) {
        for (const [y, rows, at, bytes] of levelStrips(format, level, STRIP_TEXELS * TEXEL_BYTES)) {
          state.bindTexture(gl.TEXTURE_2D, handle);
          const part = level.data.subarray(at, at + bytes);
          if (format.blockBytes) gl.compressedTexSubImage2D(gl.TEXTURE_2D, k, 0, y, level.width, rows, format.gl, part);
          else {
            state.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
            gl.texSubImage2D(gl.TEXTURE_2D, k, 0, y, level.width, rows, format.gl, gl.UNSIGNED_BYTE, part);
          }
          state.unbindTexture();
          sent += bytes / TEXEL_BYTES;
          if (sent < STRIP_TEXELS / 2) continue; // the small levels go together
          gl.flush();
          yield sent;
          sent = 0;
        }
      }
      if (sent) { gl.flush(); yield sent; }
    }
  }

  /** Copy a decoded picture to every texture that shows it: a generator, one strip or one whole picture a step, giving the texels it sent. */
  function* copy({source, textures}, image) {
    const size = {width: source.data.width, height: source.data.height}, whole = [], striped = new Map();
    const bitmap = options !== null && typeof image.close === 'function';
    for (const texture of textures) {
      if (texture.userData.anaxCutoff !== undefined || !bitmap || !formatOf(texture) || texture.type !== THREE.UnsignedByteType) whole.push(texture);
      else {
        // three.js makes the texture and sets it up; its rows follow.
        renderer.initTexture(texture);
        const handle = renderer.properties.get(texture).__webglTexture;
        if (handle) striped.set(handle, texture); // textures that agree in every setting share one
      }
    }
    if (whole.length) {
      source.data = image;
      source.dataReady = true;
      for (const texture of whole) {
        // A leaf's picture gets its own mip levels, made from its pixels (view3d-plants.js).
        if (texture.userData.anaxCutoff !== undefined) preserveCoverage(texture, texture.userData.anaxCutoff);
        texture.needsUpdate = true;
        renderer.initTexture(texture);
        texture.mipmaps = [];
      }
      source.data = size;
      source.dataReady = false;
      yield size.width * size.height * whole.length;
    }
    const gl = renderer.getContext(), state = renderer.state;
    for (const [handle, texture] of striped) {
      for (const [y, rows] of stripsOf(size.width, size.height)) {
        state.bindTexture(gl.TEXTURE_2D, handle);
        state.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
        state.pixelStorei(gl.UNPACK_SKIP_ROWS, y);
        gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, y, size.width, rows, formatOf(texture), gl.UNSIGNED_BYTE, image);
        state.pixelStorei(gl.UNPACK_SKIP_ROWS, 0);
        if (y + rows >= size.height && mipped(texture)) gl.generateMipmap(gl.TEXTURE_2D);
        state.unbindTexture();
        gl.flush(); // the GPU process starts at once, so the transfer buffer never fills
        yield size.width * rows;
      }
    }
  }

  /** Whether the GPU process is too far behind to be sent more. */
  function behind() {
    const gl = renderer.getContext();
    while (fences.length) {
      const [{fence, sent}] = fences;
      if (!gl.isContextLost() && gl.getSyncParameter(fence, gl.SYNC_STATUS) !== gl.SIGNALED && now() - sent < PATIENCE_MS) break;
      gl.deleteSync(fence);
      fences.shift();
    }
    return fences.length >= (busy() ? BUSY : BEHIND);
  }
  function run() {
    running = false;
    if (!behind()) {
      const started = now();
      let texels = 0;
      while (steps.length && texels < FRAME_TEXELS && (texels === 0 || now() - started < FRAME_MS)) {
        const step = steps[0];
        let next;
        try {
          next = step.alive() && !renderer.getContext().isContextLost() ? step.work.next() : {done: true};
        } catch (error) {
          console.warn('3D picture not uploaded', error);
          next = {done: true};
        }
        if (next.done) { steps.shift(); step.done(); } else texels += next.value;
      }
      if (texels) {
        const gl = renderer.getContext(), fence = gl.fenceSync(gl.SYNC_GPU_COMMANDS_COMPLETE, 0);
        if (fence) { fences.push({fence, sent: now()}); gl.flush(); }
        worked();
      }
    }
    if (steps.length) start();
  }
  function start() { if (!running) { running = true; frame(run); } }

  async function one(item) {
    const {source, alive} = item, blob = files.get(source);
    if (!blob || !alive()) return;
    let image = null, levels = null;
    await checked;
    try {
      if (blob.type === 'image/ktx2') levels = await transcoder.transcode(await blob.arrayBuffer(), targets.get(source).target);
      else image = options ? await decode(blob, options).catch(() => decodeWhole(blob)) : await decodeWhole(blob);
    } catch (error) {
      if (!transcoder.missing) console.warn('3D picture not decoded', error); // what is missing has been said once
      item.failed(source);
      return;
    }
    if (alive()) {
      await new Promise(done => { steps.push({alive, work: levels ? copyLevels(item, levels) : copy(item, image), done}); start(); });
      files.delete(source);
      uploaded++;
      if (levels) compressed++;
    }
    image?.close?.();
  }
  function decodeNext() {
    while (decoding < DECODERS && waiting.length) {
      const item = waiting.shift();
      decoding++;
      void one(item).finally(() => { decoding--; item.done(); decodeNext(); });
    }
  }

  return {
    loader,
    /** Whether bitmaps are decoded away from the page's thread (false: the fallback). */
    get background() { return options !== null; },
    /** A lost context: its fences are gone with it. */
    reset() { fences.length = 0; },
    /**
     * Run other uploads among the pictures', a step a turn: `work` is a generator that yields the texels each step sent; resolves to what it returns, or
     * to undefined when the context is lost or `alive()` turns false first.
     */
    steps(work, alive = () => true) {
      let result;
      const kept = (function* () { result = yield* work; })();
      return new Promise(done => { steps.push({alive, work: kept, done: () => done(result)}); start(); });
    },
    /** Pictures uploaded since the page began, models whose pictures are on their way. */
    get uploaded() { return uploaded; },
    get pending() { return open; },
    /** The KTX2 pictures uploaded, and the format they have on the card (null before the first). */
    get compressed() { return compressed; },
    get format() { return format; },
    /**
     * Decode and upload every picture of a model; resolves when all are on the card, or soon after `alive()` turns false (its tile was dropped). A picture that
     * cannot be decoded is taken off its materials, as the glTF loader leaves out one it cannot load.
     */
    async upload(root, alive = () => true) {
      const bySource = new Map();
      for (const texture of texturesOf(root)) {
        if (!files.has(texture.source)) continue;
        if (!bySource.has(texture.source)) bySource.set(texture.source, []);
        bySource.get(texture.source).push(texture);
      }
      const failed = source => root.traverse(mesh => {
        for (const material of Array.isArray(mesh.material) ? mesh.material : mesh.material ? [mesh.material] : []) {
          if (material.map?.source === source) { material.map = null; material.needsUpdate = true; }
        }
      });
      open++;
      try {
        await Promise.all([...bySource].map(([source, textures]) => new Promise(done => { waiting.push({source, textures, alive, failed, done}); decodeNext(); })));
      } finally {
        open--;
      }
    },
  };
}
