// The tiles' KTX2 pictures on the page (ADR 0096): which of the card's block formats they become, and the workers that make them (view3d-basis-worker.js).
// A picture stays compressed in the card, at a byte a texel or half of one, where it took four. view3d-pictures.js uploads what comes back.

/**
 * What a picture may become, best first: the WebGL extension that offers it, the transcoder's name for it (`target`), three.js's format, the format WebGL
 * takes it in and the bytes of a block. BC7 comes before ASTC: a desktop driver that offers both unpacks ASTC itself, on the processor. Where only the older formats are offered,
 * an opaque picture (every one the tiles have today) takes the one without alpha, which is as good and half as large, and one with alpha its `alpha` form. The last is for a card with
 * none of them.
 */
export const TARGETS = [
  {name: 'BC7', extension: 'EXT_texture_compression_bptc', target: 6, format: 'RGBA_BPTC_Format', gl: 0x8e8c, blockBytes: 16},
  {name: 'ASTC', extension: 'WEBGL_compressed_texture_astc', target: 10, format: 'RGBA_ASTC_4x4_Format', gl: 0x93b0, blockBytes: 16},
  {name: 'ETC2', extension: 'WEBGL_compressed_texture_etc', target: 0, format: 'RGB_ETC2_Format', gl: 0x9274, blockBytes: 8,
    alpha: {name: 'ETC2 with alpha', target: 1, format: 'RGBA_ETC2_EAC_Format', gl: 0x9278, blockBytes: 16}},
  {name: 'BC1', extension: 'WEBGL_compressed_texture_s3tc', target: 2, format: 'RGB_S3TC_DXT1_Format', gl: 0x83f0, blockBytes: 8,
    alpha: {name: 'BC3', target: 3, format: 'RGBA_S3TC_DXT5_Format', gl: 0x83f3, blockBytes: 16}},
  {name: 'RGBA', extension: null, target: 13, format: 'RGBAFormat', gl: 0x1908, blockBytes: 0},
];

/** The first of TARGETS the card offers, for a picture with `alpha` or an opaque one; `has(extension)` says whether it does (and turns it on). */
export function chooseTarget(has, alpha = false) {
  const target = TARGETS.find(({extension}) => extension === null || has(extension));
  return alpha && target.alpha ? target.alpha : target;
}

/** The largest side of a picture the tiles can hold: a parent's ground picture is `PixelScale` texels wide, at most this; a structure's page is half of it. */
export const MAX_SIDE = 4096;
const MAGIC = [0xab, 0x4b, 0x54, 0x58, 0x20, 0x32, 0x30, 0xbb, 0x0d, 0x0a, 0x1a, 0x0a];
/** The size, the number of mip levels and whether there is alpha, as a KTX2 file states them, or null for anything that is not a plain picture of whole blocks, or is
 * larger than the tiles' own: storage for all of its levels is made from this answer. */
export function ktx2Header(bytes) {
  if (bytes.length < 104 || MAGIC.some((value, i) => bytes[i] !== value)) return null;
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength), u32 = at => view.getUint32(at, true);
  const width = u32(20), height = u32(24), levels = u32(40);
  if (!(width >= 4 && width <= MAX_SIDE && height >= 4 && height <= MAX_SIDE) || width % 4 || height % 4 || u32(28) || u32(32) || u32(36) !== 1) return null;
  if (levels < 1 || levels > Math.floor(Math.log2(Math.max(width, height))) + 1) return null;
  // The channel of the first sample in its format descriptor: 3 is RGBA.
  const channel = u32(48) + 31;
  return {type: 'image/ktx2', width, height, levels, alpha: channel < bytes.length && (bytes[channel] & 15) === 3};
}

/** The levels of a picture without their texels: what three.js makes a texture's storage from. */
export const emptyLevels = ({width, height, levels}) => Array.from({length: levels}, (_, k) => ({width: Math.max(1, width >> k), height: Math.max(1, height >> k), data: null}));

/** The bytes of a level in a target's format. */
export const levelBytes = ({blockBytes}, width, height) => (blockBytes ? Math.ceil(width / 4) * Math.ceil(height / 4) * blockBytes : width * height * 4);

/**
 * The strips a level is copied in, [first row, rows, first byte, bytes], each whole blocks and at most `most` bytes (one row of blocks at least).
 */
export function levelStrips(target, {width, height}, most) {
  const step = target.blockBytes ? 4 : 1, row = target.blockBytes ? Math.ceil(width / 4) * target.blockBytes : width * 4, rows = Math.max(1, Math.floor(most / row)) * step, strips = [];
  for (let y = 0; y < height; y += rows) strips.push([y, Math.min(rows, height - y), y / step * row, Math.ceil(Math.min(rows, height - y) / step) * row]);
  return strips;
}

/**
 * The workers. `transcode(buffer, target)` (it takes the buffer) resolves to the levels; it rejects for a picture that cannot be read, and for every one once
 * WebAssembly or the transcoder is known to be missing, when `unavailable(reason)` has been called once. Workers start with the first pictures, at most
 * `most` of them, and stay for the page's life. Each has one picture at a time and the rest wait here, so a picture that stops the module costs no other its
 * bytes: its worker is ended and the next picture starts another. `make()` starts one (tests pass their own).
 */
export function createTranscoder({most = 2, unavailable = () => {}, make = () => new Worker(new URL('./view3d-basis-worker.js', import.meta.url))} = {}) {
  const workers = new Set(), waiting = []; // {worker, job}; a job is {id, buffer, target, resolve, reject}
  let next = 0, missing = null;
  function drop(entry, error) {
    workers.delete(entry);
    entry.worker.terminate?.();
    entry.job?.reject(error);
    entry.job = null;
  }
  function giveUp(reason) {
    if (missing) return;
    missing = new Error(reason);
    for (const entry of [...workers]) drop(entry, missing);
    for (const {reject} of waiting.splice(0)) reject(missing);
    unavailable(reason);
  }
  function start() {
    const entry = {worker: make(), job: null};
    entry.worker.onmessage = ({data}) => {
      if (data.id === null) { giveUp(data.error); return; }
      if (entry.job?.id !== data.id) return;
      const {resolve, reject} = entry.job;
      entry.job = null;
      if (data.error) reject(new Error(data.error)); else resolve(data.levels);
      if (data.broken) drop(entry);
      pump();
    };
    entry.worker.onerror = event => { event.preventDefault?.(); giveUp(event.message || 'the worker did not start'); };
    workers.add(entry);
    return entry;
  }
  function pump() {
    while (waiting.length && !missing) {
      let entry = [...workers].find(({job}) => !job);
      if (!entry && workers.size >= most) return;
      try {
        entry ??= start();
      } catch (error) {
        giveUp(String(error?.message ?? error));
        return;
      }
      const {id, buffer, target} = entry.job = waiting.shift();
      entry.worker.postMessage({id, buffer, target}, [buffer]);
    }
  }
  return {
    get missing() { return missing?.message ?? null; },
    get workers() { return workers.size; },
    transcode(buffer, target) {
      if (missing) return Promise.reject(missing);
      return new Promise((resolve, reject) => {
        waiting.push({id: ++next, buffer, target, resolve, reject});
        pump();
      });
    },
  };
}
