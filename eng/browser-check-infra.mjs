// Infrastructure helpers for eng/test-demo-browser.mjs: which failures are the machine's and not the code's, and the run's temp folder.
//
// The 3D check drives Chrome on software WebGL (SwiftShader). On a busy machine Chrome's GPU process can be lost, the page's WebGL
// context can be lost, Chrome can crash or stop answering, and a page can miss its load deadline. None of that says anything about the
// code under test, so the check retries those, once or twice, on a fresh Chrome. An assertion failure is the code's verdict: it is never
// retried and never classified as infrastructure, whatever else the browser reported at the same time.
import {randomBytes} from 'node:crypto';
import {mkdir, rm} from 'node:fs/promises';
import {rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';

export const INFRASTRUCTURE_CAUSES = ['gpu-process-lost', 'webgl-context-lost', 'browser-crashed', 'browser-unresponsive',
  'startup-timeout', 'load-timeout'];

// A wait that ran out. `ms` is its deadline: the long ones (30 s and over) wait for a page or its tiles to load, the short ones for the
// result of something the test just did.
export class WaitTimeout extends Error {
  constructor(label, ms) {
    super('Timed out waiting for ' + label);
    this.name = 'WaitTimeout';
    this.label = label;
    this.ms = ms;
  }
}
export const LOAD_WAIT_MS = 30000;

// A failure that is the machine's, raised where the cause is known for certain. `kind` is one of INFRASTRUCTURE_CAUSES.
export class InfrastructureError extends Error {
  constructor(kind, detail, options) {
    super(`${kind}: ${detail}`, options);
    this.name = 'InfrastructureError';
    this.kind = kind;
    this.detail = detail;
  }
}

export const isAssertion = error => error?.name === 'AssertionError' || error?.code === 'ERR_ASSERTION';

// What Chrome and the page say when the GPU or the browser dies. These are matched against the text of CDP errors, page log entries and
// Chrome's own stderr, never against an assertion's message.
export const SIGNS = [
  ['gpu-process-lost', /GPU state invalid|WaitForGetOffsetInRange|GPU process (?:exited|crashed|was lost|isn't usable)|Lost the GPU|Channel is lost|Failed to create GPU channel|GPU process launch failed/i],
  ['webgl-context-lost', /context[ _]lost|CONTEXT_LOST/i],
  ['browser-crashed', /Target crashed|Inspector\.targetCrashed|Render process gone|renderer process (?:crashed|gone)|Aw, Snap|Chrome exited|Chrome connection closed|Target closed|Session with given id not found|Not attached to an active page/i],
  ['browser-unresponsive', /Chrome did not answer/],
  ['startup-timeout', /Process did not announce its address|Timed out waiting for Chrome\b/],
];
const STRONG = new Set(['gpu-process-lost', 'webgl-context-lost', 'browser-crashed']);

const firstLine = text => String(text).split('\n')[0].slice(0, 300);
export const signOf = (text, causes = null) => SIGNS.find(([cause, pattern]) => (!causes || causes.has(cause)) && pattern.test(text))?.[0] ?? null;

// Is this error the machine's, and which kind? `distress` is what the browser reported during the attempt (strings from Chrome's
// stderr, the page's log and the CDP events), `pageErrors` the exceptions and errors the page itself raised that are not about the GPU.
// In order:
//   1. an assertion is the code's verdict: never infrastructure;
//   2. an error that names a lost GPU, context, browser or answer is infrastructure;
//   3. any other error is infrastructure when the browser reported a lost GPU, context or crash during the attempt, since the page
//      then fails in whatever way it was using the dead GPU;
//   4. a long wait (a page or tiles loading) that ran out while the page raised no error is a slow machine;
//   5. everything else (a short wait, a TypeError, a bad status) is the code's.
export function classify(error, {distress = [], pageErrors = []} = {}) {
  if (isAssertion(error)) return {infrastructure: false, cause: 'assertion'};
  if (error instanceof InfrastructureError) return {infrastructure: true, cause: error.kind, detail: error.detail};
  const message = String(error?.message ?? error);
  const own = signOf(message);
  if (own) return {infrastructure: true, cause: own, detail: firstLine(message)};
  for (const line of distress) {
    const cause = signOf(line, STRONG);
    if (cause) return {infrastructure: true, cause, detail: `${firstLine(message)} (after: ${firstLine(line).slice(0, 160)})`};
  }
  const longWait = (error instanceof WaitTimeout ? error.ms : /^Timed out waiting for /.test(message) ? 0 : -1) >= LOAD_WAIT_MS;
  if (longWait && pageErrors.length === 0) return {infrastructure: true, cause: 'load-timeout', detail: firstLine(message)};
  return {infrastructure: false, cause: error instanceof WaitTimeout ? 'wait-timeout' : 'error'};
}

// ---- the run's temp folder ---------------------------------------------------------------------------------------------------------

// `fs.mkdtemp` on this machine keeps the template's XXXXXX and appends the random part (anax-demo-browser-XXXXXXab12Cd), so the name is
// made here: the process id for whoever has to find a leftover, random bytes for uniqueness, and mkdir, which fails if it exists.
export async function createWorkspace(prefix = 'anax-demo-browser', base = tmpdir()) {
  const folder = join(base, `${prefix}-${process.pid}-${randomBytes(6).toString('hex')}`);
  await mkdir(folder, {mode: 0o700});
  return folder;
}

export const keepTemp = (env = process.env, argv = process.argv) => argv.includes('--keep-temp') || /^(1|true|yes)$/i.test(env.ANAX_DEMO_KEEP_TEMP ?? '');

// Make `folder` go away on every way out: `release()` (the normal path, after success or failure), a signal (SIGINT, SIGTERM and SIGHUP:
// `onSignal` stops the children first, then the folder goes, then the process exits with the signal's conventional status), and, as a
// last resort for an exit that skips the finally, the process's own 'exit' event (synchronous work only). With `keep` nothing is
// removed and the folder is named once for whoever wants it.
export function guardWorkspace(folder, {keep = keepTemp(), onSignal = async () => {}, log = console.error} = {}) {
  const remove = () => rm(folder, {recursive: true, force: true, maxRetries: 5});
  const handlers = new Map();
  for (const [name, status] of [['SIGINT', 130], ['SIGTERM', 143], ['SIGHUP', 129]]) {
    const handler = async () => {
      try { await onSignal(); } catch { /* the folder still goes */ }
      if (!keep) await remove().catch(() => {});
      process.exit(status);
    };
    handlers.set(name, handler);
    process.on(name, handler);
  }
  const atExit = () => { if (!keep) { try { rmSync(folder, {recursive: true, force: true, maxRetries: 5}); } catch { /* nothing more to do */ } } };
  process.on('exit', atExit);
  return {
    folder,
    async release() {
      for (const [name, handler] of handlers) process.off(name, handler);
      process.off('exit', atExit);
      if (keep) log(`Kept the browser check's temp folder: ${folder} (remove it when done)`);
      else await remove();
    },
  };
}

// Run `body(folder)` in a fresh guarded folder; the folder is gone afterwards however `body` ends.
export async function withWorkspace(body, options = {}) {
  const guard = guardWorkspace(await createWorkspace(options.prefix, options.base), options);
  try { return await body(guard.folder); } finally { await guard.release(); }
}
