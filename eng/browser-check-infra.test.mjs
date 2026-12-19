// Guards for eng/browser-check-infra.mjs: the check retries only the machine's failures, never an assertion, and never leaves its temp folder.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {once} from 'node:events';
import {access, mkdtemp, readdir, rm, stat, writeFile} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import test from 'node:test';
import {InfrastructureError, WaitTimeout, classify, createWorkspace, guardWorkspace, keepTemp, withWorkspace} from './browser-check-infra.mjs';

const module = fileURLToPath(new URL('./browser-check-infra.mjs', import.meta.url));
const exists = path => access(path).then(() => true, () => false);

const GPU_LINE = '[2092349:1:0100/000000.055417:ERROR:gpu/ipc/client/command_buffer_proxy_impl.cc:476] GPU state invalid after WaitForGetOffsetInRange.';
const CONTEXT_LINE = 'WebGL: CONTEXT_LOST_WEBGL: loseContext: context lost';

test('an assertion failure is never infrastructure, whatever the browser said or the assertion says', () => {
  const failures = [
    () => assert.equal(1, 2, 'both regions drawn'),
    () => assert.ok(false, 'the GPU state invalid after WaitForGetOffsetInRange'),
    () => assert.deepEqual(['Chrome did not answer Runtime.evaluate'], []),
    () => assert.fail('Target crashed'),
    () => assert.match('x', /context lost/),
  ];
  const evidence = {distress: [GPU_LINE, CONTEXT_LINE, 'Inspector.targetCrashed', 'Chrome exited (SIGKILL)'], pageErrors: []};
  for (const fail of failures) {
    let error;
    try { fail(); } catch (caught) { error = caught; }
    assert.ok(error, 'the assertion failed');
    for (const context of [undefined, {}, evidence]) {
      assert.deepEqual(classify(error, context), {infrastructure: false, cause: 'assertion'});
    }
  }
  // A look-alike (an error carrying the assertion code) counts too, and nothing built from an assertion becomes retryable by wrapping.
  const coded = Object.assign(new Error('GPU state invalid after WaitForGetOffsetInRange'), {code: 'ERR_ASSERTION'});
  assert.equal(classify(coded, {distress: [GPU_LINE]}).infrastructure, false);
});

test('the browser\'s own failures are infrastructure, each with its cause', () => {
  const cases = [
    [new Error('Chrome did not answer Runtime.evaluate'), 'browser-unresponsive'],
    [new Error('Chrome did not answer Page.captureScreenshot'), 'browser-unresponsive'],
    [new Error('Chrome connection closed'), 'browser-crashed'],
    [new Error('Target crashed'), 'browser-crashed'],
    [new Error('Session with given id not found.'), 'browser-crashed'],
    [new Error('GPU state invalid after WaitForGetOffsetInRange.'), 'gpu-process-lost'],
    [new Error('WebGL: CONTEXT_LOST_WEBGL'), 'webgl-context-lost'],
    [new Error('Process did not announce its address.\nsome output'), 'startup-timeout'],
    [new WaitTimeout('Chrome with WebGL', 12000), 'startup-timeout'],
    [new InfrastructureError('gpu-process-lost', 'the GPU went'), 'gpu-process-lost'],
  ];
  for (const [error, cause] of cases) {
    const verdict = classify(error);
    assert.equal(verdict.infrastructure, true, error.message);
    assert.equal(verdict.cause, cause, error.message);
  }
});

test('a wait that ran out is infrastructure only for a load wait with a quiet page, or when the browser reported the loss', () => {
  // A page or its tiles loading (30 s and over) with nothing wrong in the page: a slow machine.
  assert.deepEqual(classify(new WaitTimeout('http://127.0.0.1:1/3d', 90000), {pageErrors: []}),
    {infrastructure: true, cause: 'load-timeout', detail: 'Timed out waiting for http://127.0.0.1:1/3d'});
  // The same wait when the page raised an error since it navigated: the code's.
  assert.equal(classify(new WaitTimeout('both region tiles', 90000), {pageErrors: ['TypeError: x is undefined']}).infrastructure, false);
  // A short wait (the result of something the test just did) is the code's, even on a busy machine...
  assert.deepEqual(classify(new WaitTimeout('the grove loaded', 12000), {}), {infrastructure: false, cause: 'wait-timeout'});
  assert.equal(classify(new WaitTimeout('terrain at 680, 470', 30000 - 1), {}).infrastructure, false);
  // ...unless the GPU or the page was lost: then the wait ran out because of that.
  assert.equal(classify(new WaitTimeout('the grove loaded', 12000), {distress: [GPU_LINE]}).cause, 'gpu-process-lost');
  assert.equal(classify(new WaitTimeout('the grove loaded', 12000), {distress: [CONTEXT_LINE]}).cause, 'webgl-context-lost');
  // A timeout that reaches the classifier as plain text (not the class) is told by its message and gets the same treatment.
  assert.equal(classify(new Error('Timed out waiting for something'), {}).infrastructure, false);
});

test('an ordinary error is the code\'s unless the browser reported a lost GPU, context or crash', () => {
  const typeError = new TypeError('Cannot read properties of null (reading \'getContext\')');
  assert.deepEqual(classify(typeError, {}), {infrastructure: false, cause: 'error'});
  assert.equal(classify(typeError, {distress: ['some unrelated warning']}).infrastructure, false);
  assert.equal(classify(typeError, {distress: [GPU_LINE]}).cause, 'gpu-process-lost');
  assert.equal(classify(typeError, {distress: ['x', 'Inspector.targetCrashed']}).cause, 'browser-crashed');
  // A browser that merely stopped answering a probe is not by itself proof against an unrelated error.
  assert.equal(classify(typeError, {distress: ['Chrome did not answer Runtime.evaluate']}).infrastructure, false);
  assert.equal(classify(new Error('{"exception":{"description":"Error: bad status 404"}}'), {}).infrastructure, false);
});

test('the temp folder has a real name, is private and unique', async () => {
  const base = await mkdtemp(join(tmpdir(), 'anax-infra-test-'));
  try {
    const a = await createWorkspace('anax-demo-browser', base), b = await createWorkspace('anax-demo-browser', base);
    assert.notEqual(a, b);
    for (const folder of [a, b]) {
      assert.doesNotMatch(folder.slice(base.length), /XXXXXX/);
      assert.match(folder.slice(base.length + 1), /^anax-demo-browser-\d+-[0-9a-f]{12}$/);
      assert.equal((await stat(folder)).mode & 0o777, 0o700);
    }
  } finally {
    await rm(base, {recursive: true, force: true});
  }
});

test('the temp folder is removed when the run succeeds, fails or is told to keep it', async () => {
  const base = await mkdtemp(join(tmpdir(), 'anax-infra-test-'));
  try {
    let seen;
    const result = await withWorkspace(async folder => { seen = folder; await writeFile(join(folder, 'profile'), 'x'); return 42; }, {base, keep: false});
    assert.equal(result, 42);
    assert.equal(await exists(seen), false, 'removed after success');

    await assert.rejects(withWorkspace(async folder => { seen = folder; await writeFile(join(folder, 'profile'), 'x'); assert.equal(1, 2, 'a check failed'); }, {base, keep: false}),
      assert.AssertionError);
    assert.equal(await exists(seen), false, 'removed after an assertion failure');

    await assert.rejects(withWorkspace(async folder => { seen = folder; throw new Error('Chrome did not answer'); }, {base, keep: false}), /Chrome did not answer/);
    assert.equal(await exists(seen), false, 'removed after an infrastructure failure');

    const messages = [];
    await assert.rejects(withWorkspace(async folder => { seen = folder; throw new Error('boom'); }, {base, keep: true, log: line => messages.push(line)}), /boom/);
    assert.equal(await exists(seen), true, 'kept on request');
    assert.ok(messages.some(line => line.includes(seen)), 'says where the kept folder is');
    assert.deepEqual((await readdir(base)).length, 1);
  } finally {
    await rm(base, {recursive: true, force: true});
  }
});

test('the switches that keep the folder: --keep-temp and ANAX_DEMO_KEEP_TEMP', () => {
  assert.equal(keepTemp({}, ['node', 'x.mjs']), false);
  assert.equal(keepTemp({}, ['node', 'x.mjs', '--only-3d', '--keep-temp']), true);
  for (const value of ['1', 'true', 'YES']) assert.equal(keepTemp({ANAX_DEMO_KEEP_TEMP: value}, []), true, value);
  for (const value of ['', '0', 'false']) assert.equal(keepTemp({ANAX_DEMO_KEEP_TEMP: value}, []), false, value);
});

// A child process that makes a guarded folder, reports it, and then waits, dies or exits as asked.
async function runChild(base, how) {
  const program = `
    import {createWorkspace, guardWorkspace} from ${JSON.stringify(module)};
    const folder = await createWorkspace('anax-demo-browser', ${JSON.stringify(base)});
    guardWorkspace(folder, {onSignal: async () => { console.log('stopped children'); }});
    console.log(folder);
    ${how};
  `;
  const run = spawn(process.execPath, ['--input-type=module', '-e', program], {stdio: ['ignore', 'pipe', 'ignore']});
  let output = '';
  run.stdout.on('data', chunk => { output += chunk; });
  return {run, output: () => output, folder: () => output.split('\n')[0]};
}
const until = async (check, label) => { for (let i = 0; i < 200; i++) { if (await check()) return; await new Promise(done => setTimeout(done, 25)); } assert.fail('timed out waiting for ' + label); };

test('the temp folder is removed when the run is stopped by a signal, after the children are stopped', async () => {
  const base = await mkdtemp(join(tmpdir(), 'anax-infra-test-'));
  try {
    for (const [signal, status] of [['SIGTERM', 143], ['SIGINT', 130], ['SIGHUP', 129]]) {
      const child = await runChild(base, 'setInterval(() => {}, 1000)');
      await until(() => child.folder() !== '' && child.output().includes('\n'), 'the folder to be reported');
      assert.equal(await exists(child.folder()), true);
      child.run.kill(signal);
      const [code] = await once(child.run, 'exit');
      assert.equal(code, status, signal);
      assert.equal(await exists(child.folder()), false, `removed after ${signal}`);
      assert.match(child.output(), /stopped children/);
    }
  } finally {
    await rm(base, {recursive: true, force: true});
  }
});

test('the temp folder is removed even when the process exits without unwinding', async () => {
  const base = await mkdtemp(join(tmpdir(), 'anax-infra-test-'));
  try {
    for (const how of ['process.exit(3)', 'throw new Error("Chrome did not answer")']) {
      const child = await runChild(base, how);
      const [code] = await once(child.run, 'exit');
      assert.notEqual(code, 0);
      assert.equal(await exists(child.folder()), false, how);
    }
  } finally {
    await rm(base, {recursive: true, force: true});
  }
});

test('guardWorkspace with keep removes nothing', async () => {
  const base = await mkdtemp(join(tmpdir(), 'anax-infra-test-'));
  try {
    const folder = await createWorkspace('anax-demo-browser', base);
    const lines = [];
    const guard = guardWorkspace(folder, {keep: true, log: line => lines.push(line)});
    await guard.release();
    assert.equal(await exists(folder), true);
    assert.match(lines.join('\n'), new RegExp(folder.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
  } finally {
    await rm(base, {recursive: true, force: true});
  }
});
