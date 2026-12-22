// The caustic patterns' trace off the page's thread (ADR 0095): a module worker of the page's own origin, which `script-src 'self'` allows. It gets the normal
// map's bytes and a look's sun and lean, and answers with the patterns and the texture array's bytes (view3d-caustics.js), or with what went wrong.
import {causticArrayBytes, causticPatterns} from './view3d-caustics.js';

self.onmessage = async ({data: {id, rgb, size, sun, lean}}) => {
  try {
    const patterns = await causticPatterns(rgb, size, {sun, lean}), bytes = patterns && causticArrayBytes(rgb, size, patterns);
    const buffers = patterns ? [bytes.buffer, ...patterns.layers.flatMap(layer => layer.brackets.flatMap(bracket => bracket.levels.map(level => level.buffer)))] : [];
    self.postMessage({id, patterns, bytes}, buffers);
  } catch (error) {
    self.postMessage({id, error: String(error?.message ?? error)});
  }
};
