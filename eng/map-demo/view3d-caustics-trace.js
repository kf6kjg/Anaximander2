// Where the caustic patterns are traced (ADR 0095): in a worker, or on the page a few milliseconds at a time where there is none. Either way the same bytes.
import {causticArrayBytes, causticPatterns} from './view3d-caustics.js';

/** The page's share of a trace it does itself, before it lets a frame through (ms). */
export const TRACE_SLICE_MS = 6;
/** A worker silent for this long (ms) is given up: the page traces instead. The slowest trace measured took 5 s. */
export const WORKER_PATIENCE_MS = 60000;

const makeWorker = () => new Worker(new URL('./view3d-caustics-worker.js', import.meta.url), {type: 'module', name: 'anax-caustics'});

function inWorker(request, {make, patience}) {
  return new Promise((done, failed) => {
    const worker = make();
    const end = (settle, value) => { clearTimeout(timer); worker.terminate(); settle(value); };
    const timer = setTimeout(() => end(failed, new Error('the worker did not answer')), patience);
    worker.onmessage = ({data}) => (data.error ? end(failed, new Error(data.error)) : end(done, {patterns: data.patterns, bytes: data.bytes}));
    worker.onerror = event => { event.preventDefault?.(); end(failed, new Error(event.message || 'the worker did not start')); };
    worker.onmessageerror = () => end(failed, new Error('the worker\'s answer could not be read'));
    worker.postMessage(request);
  });
}

/**
 * The patterns of a normal map's bytes `rgb` (`size` a side) for one look's `sun` and `lean`: {patterns, bytes, worker (whether one made them)}, `patterns` null
 * where the map does not allow any (causticPatterns). `stale()` true ends a trace on the page early (then null).
 */
export async function traceCaustics({rgb, size, sun, lean}, {make = typeof Worker === 'undefined' ? null : makeWorker, patience = WORKER_PATIENCE_MS, stale = () => false,
  now = () => performance.now(), rest = () => new Promise(resolve => setTimeout(resolve, 0))} = {}) {
  if (make) {
    try {
      return {...await inWorker({rgb, size, sun: [...sun], lean: [...lean]}, {make, patience}), worker: true};
    } catch (error) {
      console.info(`3D caustic patterns are traced on the page: ${error.message}`);
    }
  }
  class Stale extends Error {}
  let since = now();
  const pause = () => {
    if (stale()) throw new Stale();
    return now() - since < TRACE_SLICE_MS ? undefined : rest().then(() => { since = now(); });
  };
  try {
    const patterns = await causticPatterns(rgb, size, {sun, lean}, pause);
    return {patterns, bytes: patterns && causticArrayBytes(rgb, size, patterns), worker: false};
  } catch (error) {
    if (error instanceof Stale) return null;
    throw error;
  }
}
