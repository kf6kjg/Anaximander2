// Turns a KTX2 picture's blocks (UASTC) into the card's own block format, off the page's thread (ADR 0096), with basis_universal's transcoder: its plain C
// WebAssembly module, which needs no generated JavaScript and so no eval. A worker takes its policy from its own file's answer, and only this one's allows
// WebAssembly ('wasm-unsafe-eval'); the page's does not change. In: {id, buffer, target}, `target` one of view3d-ktx2.js's TARGETS. Out: {id, levels: [{width,
// height, data}]}, largest first, or {id, error}; {error, id: null} when the module itself cannot be used.
const MODULE = './vendor/basis/basisu_transcoder_module_st.wasm';

const ready = (async () => {
  let memory;
  // The system interface the module asks for: no arguments, no files, and its messages go nowhere.
  const zero = (...at) => { const view = new DataView(memory.buffer); for (const a of at) view.setUint32(a, 0, true); return 0; };
  const system = {args_sizes_get: (a, b) => zero(a, b), args_get: () => 0, environ_sizes_get: (a, b) => zero(a, b), environ_get: () => 0, fd_close: () => 0, fd_fdstat_get: () => 8, fd_seek: () => 8,
    fd_write(fd, parts, count, written) {
      const view = new DataView(memory.buffer);
      let sum = 0;
      for (let i = 0; i < count; i++) sum += view.getUint32(parts + 8 * i + 4, true);
      view.setUint32(written, sum, true);
      return 0;
    },
    proc_exit(code) { throw new Error(`the transcoder ended (${code})`); }};
  const answer = await fetch(new URL(MODULE, self.location.href));
  if (!answer.ok) throw new Error(`the transcoder was not found (${answer.status})`);
  const {instance: {exports}} = await WebAssembly.instantiate(await answer.arrayBuffer(), {wasi_snapshot_preview1: system});
  memory = exports.memory;
  try { exports._start?.(); } catch { /* a library has no main: its constructors have run */ }
  exports.bt_init();
  return exports;
})();
ready.catch(error => self.postMessage({id: null, error: String(error?.message ?? error)}));

function transcode(x, buffer, target) {
  const source = x.bt_alloc(BigInt(buffer.byteLength));
  if (!source) throw new Error('no memory');
  new Uint8Array(x.memory.buffer, Number(source), buffer.byteLength).set(new Uint8Array(buffer));
  const file = x.bt_ktx2_open(source, buffer.byteLength);
  try {
    if (!file || !x.bt_ktx2_is_uastc_ldr_4x4(file) || !x.bt_ktx2_start_transcoding(file)) throw new Error('not a KTX2 picture of ours');
    const plain = x.bt_basis_transcoder_format_is_uncompressed(target), unit = x.bt_basis_get_bytes_per_block_or_pixel(target), levels = [];
    for (let level = 0; level < x.bt_ktx2_get_levels(file); level++) {
      const width = x.bt_ktx2_get_level_orig_width(file, level, 0, 0), height = x.bt_ktx2_get_level_orig_height(file, level, 0, 0);
      const units = plain ? width * height : x.bt_ktx2_get_level_total_blocks(file, level, 0, 0), size = units * unit, at = x.bt_alloc(BigInt(size));
      if (!at) throw new Error('no memory');
      try {
        if (!x.bt_ktx2_transcode_image_level(file, level, 0, 0, at, units, target, 0, 0, 0, -1, -1, 0n)) throw new Error(`level ${level} was not transcoded`);
        levels.push({width, height, data: new Uint8Array(x.memory.buffer, Number(at), size).slice()});
      } finally {
        x.bt_free(at);
      }
    }
    return levels;
  } finally {
    if (file) x.bt_ktx2_close(file);
    x.bt_free(source);
  }
}

self.onmessage = async ({data: {id, buffer, target}}) => {
  let x;
  try { x = await ready; } catch { return; } // said once, above
  try {
    const levels = transcode(x, buffer, target);
    self.postMessage({id, levels}, levels.map(level => level.data.buffer));
  } catch (error) {
    // After a trap the module's memory may be anything: the page ends this worker and gives the next picture to another.
    self.postMessage({id, error: String(error?.message ?? error), broken: typeof WebAssembly === 'object' && error instanceof WebAssembly.RuntimeError});
  }
};
