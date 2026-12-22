// node eng/fidelity/ktx2-rgba.mjs < picture.ktx2 > texels: a KTX2 drape (ADR 0096) as its width and height (two little-endian 32-bit numbers) and RGBA rows from the top, by the
// 3D page's own worker code and the vendored transcoder (eng/vendor-basis.py). fidglb.py calls it.
import {readFile} from 'node:fs/promises';
import vm from 'node:vm';

const demo = new URL('../map-demo/', import.meta.url), RGBA = 13;
const chunks = [];
for await (const chunk of process.stdin) chunks.push(chunk);
const file = Uint8Array.from(Buffer.concat(chunks));
const answers = [], self = {location: {href: 'http://127.0.0.1/view3d-basis-worker.js'}, postMessage: data => answers.push(data)};
vm.runInNewContext(await readFile(new URL('view3d-basis-worker.js', demo), 'utf8'), {self, WebAssembly, URL, DataView, Uint8Array, BigInt, Number, Error, String,
  fetch: async url => { const module = await readFile(new URL('.' + new URL(url).pathname, demo)); return {ok: true, arrayBuffer: async () => Uint8Array.from(module).buffer}; }});
await self.onmessage({data: {id: 1, buffer: file.buffer, target: RGBA}});
const [{error, levels}] = answers;
if (error) {
  console.error(error);
  process.exitCode = 1;
} else {
  const size = Buffer.alloc(8);
  size.writeUInt32LE(levels[0].width, 0);
  size.writeUInt32LE(levels[0].height, 4);
  process.stdout.write(Buffer.concat([size, Buffer.from(levels[0].data)]));
}
