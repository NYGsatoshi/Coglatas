import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import test from 'node:test';
import { observationPath, readAndValidateObservation, runWithExecutionEvidence, sha256 } from './frontend-execution-evidence.mjs';

const source = resolve('.'), cli = join(source, 'node_modules/@playwright/test/cli.js');
const reporterUrl = pathToFileURL(join(source, 'tests/ui/frontend-execution-reporter.mjs')).href;
const playwrightUrl = pathToFileURL(join(source, 'node_modules/@playwright/test/index.mjs')).href;
const configUrl = pathToFileURL(join(source, 'playwright.config.ts')).href;

function inspectActualConfig(env) {
  return spawnSync(process.execPath, ['--input-type=module', '-e', `
    const {default:config}=await import(${JSON.stringify(configUrl)});
    process.stdout.write(JSON.stringify({reporter:config.reporter,workers:config.workers,retries:config.retries,
      fullyParallel:config.fullyParallel,trace:config.use.trace,screenshot:config.use.screenshot,video:config.use.video}));
  `], { cwd: source, env, encoding: 'utf8' });
}

function fixture(body, reporterOverride = '', extra = {}) {
  const root = mkdtempSync(join(tmpdir(), 'frontend-native-evidence-'));
  writeFileSync(join(root, '.gitignore'), 'artifacts/\nrunner-output/\n');
  writeFileSync(join(root, 'package.json'), '{"type":"module"}\n');
  writeFileSync(join(root, 'fixture.spec.mjs'), `import {test,expect} from ${JSON.stringify(playwrightUrl)};
    ${body}
  `);
  writeFileSync(join(root, 'reporter.mjs'), `import Reporter from ${JSON.stringify(reporterUrl)};
    import {mkdirSync,readFileSync,writeFileSync,unlinkSync} from 'node:fs'; import {join} from 'node:path';
    export default class extends Reporter { ${reporterOverride} }
  `);
  if (extra.globalTeardown === true) {
    writeFileSync(join(root, 'teardown.mjs'), `export default ()=>{throw new Error('private-teardown-error')};\n`);
    extra = { ...extra, globalTeardown: join(root, 'teardown.mjs') };
  }
  writeFileSync(join(root, 'config.mjs'), `export default ${JSON.stringify({
    build: { external: ['**/*.mjs'] }, testDir: root, testMatch: 'fixture.spec.mjs', outputDir: join(root, 'runner-output'),
    fullyParallel: true, workers: 1, retries: 2, reporter: [[join(root, 'reporter.mjs')]],
    projects: [{ name: 'chromium-desktop' }, { name: 'chromium-mobile' }], ...extra,
  })};\n`);
  const git = (...args) => execFileSync('/usr/bin/git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  git('init', '--quiet'); git('add', '.');
  git('-c', 'user.name=Control', '-c', 'user.email=control@example.test', 'commit', '--quiet', '-m', 'synthetic native reporter control');
  const sha = git('rev-parse', 'HEAD');
  mkdirSync(join(root, 'artifacts/ci'), { recursive: true });
  writeFileSync(join(root, 'artifacts/ci/frontend-build-sha'), sha + '\n');
  const env = { ...process.env, CI: 'true', COGLATAS_FRONTEND_EXECUTION_EVIDENCE: '1', GITHUB_SHA: sha,
    GITHUB_RUN_ID: '1234', GITHUB_RUN_ATTEMPT: '1', GITHUB_JOB: 'frontend-test' };
  return { root, env };
}

async function execute(control, mutate) {
  const calls = [], native = [];
  const result = await runWithExecutionEvidence({ repoRoot: control.root, env: control.env,
    runPlaywright: (phase, env) => {
      calls.push(phase);
      const run = spawnSync(process.execPath, [cli, 'test', '--config', join(control.root, 'config.mjs'),
        ...(phase === 'discovery' ? ['--list'] : [])], { cwd: control.root, env, encoding: 'utf8', timeout: 30000 });
      assert.equal(run.error, undefined);
      native.push({ phase, status: run.status, stdout: run.stdout, stderr: run.stderr });
      mutate?.(phase, env);
      return run.status ?? 1;
    } });
  const file = join(control.root, observationPath);
  return { result, calls, native, observation: existsSync(file)
    ? readAndValidateObservation(file, { repoRoot: control.root, env: control.env }) : null };
}

void test('pinned native Playwright records pass and runtime skip without leaking private values', async () => {
  const control = fixture(`test('private-title-pass',async()=>{expect(1).toBe(1)});
    test('private-title-runtime-skip',async()=>{test.skip(true,'private-skip-reason')});`);
  try {
    const result = await execute(control, (phase, env) => {
      if (phase !== 'discovery') return;
      const baseline = inspectActualConfig({ ...env, COGLATAS_FRONTEND_EXECUTION_EVIDENCE: '0' });
      const enabled = inspectActualConfig(env);
      assert.equal(baseline.status, 0, baseline.stderr); assert.equal(enabled.status, 0, enabled.stderr);
      const original = JSON.parse(baseline.stdout), changed = JSON.parse(enabled.stdout);
      assert.deepEqual(original.reporter, [['list'], ['html', { outputFolder: 'playwright-report', open: 'never' }],
        ['junit', { outputFile: 'test-results/playwright-results.xml' }]]);
      assert.deepEqual(changed, { ...original, reporter: [...original.reporter, ['./tests/ui/frontend-execution-reporter.mjs']] });
      assert.equal(changed.workers, 1); assert.equal(changed.retries, 2); assert.equal(changed.fullyParallel, true);
      const publicRun = inspectActualConfig({ ...env, COGLATAS_FRONTEND_EXECUTION_EVIDENCE: '0', COGLATAS_PUBLIC_HTTPS_SMOKE: '1' });
      assert.equal(publicRun.status, 0, publicRun.stderr);
      const publicConfig = JSON.parse(publicRun.stdout);
      assert.deepEqual(publicConfig.reporter, [['list']]);
      assert.deepEqual([publicConfig.trace, publicConfig.screenshot, publicConfig.video], ['off', 'off', 'off']);
      const conflict = inspectActualConfig({ ...env, COGLATAS_PUBLIC_HTTPS_SMOKE: '1' });
      assert.equal(conflict.status, 1); assert.equal(conflict.stdout, '');
    });
    assert.equal(result.result, 0, JSON.stringify(result.native));
    assert.deepEqual(result.calls, ['discovery', 'execution']);
    assert.equal(result.observation.discovery.tests.length, 4);
    assert.ok(result.observation.discovery.tests.every((entry) => entry.declaredExpectedStatus === 'passed'));
    const skipped = result.observation.execution.tests.filter((entry) => entry.outcome === 'skipped');
    assert.equal(skipped.length, 2);
    for (const entry of skipped) {
      assert.equal(entry.attempts[0].status, 'skipped'); assert.equal(entry.attempts[0].expectedStatus, 'skipped');
      assert.deepEqual(entry.attempts[0].skipReasonSha256s, [sha256(JSON.stringify(['skip', 'private-skip-reason']))]);
    }
    assert.equal(readFileSync(join(control.root, observationPath), 'utf8').includes('private-'), false);
  } finally { rmSync(control.root, { recursive: true, force: true }); }
});

void test('pinned native retry-success preserves first failures and existing successful exit policy', async () => {
  const control = fixture(`test('private-retry',async({},info)=>{if(info.retry===0)throw new Error('private-assertion')});`);
  try {
    const result = await execute(control);
    assert.equal(result.result, 0, JSON.stringify(result.native));
    assert.ok(result.observation.execution.tests.every((entry) => entry.outcome === 'flaky'));
    for (const entry of result.observation.execution.tests) {
      assert.deepEqual(entry.attempts.map((attempt) => [attempt.retry, attempt.status]), [[0, 'failed'], [1, 'passed']]);
      assert.notEqual(entry.attempts[0].workerIndex, entry.attempts[1].workerIndex);
    }
    assert.equal(readFileSync(join(control.root, observationPath), 'utf8').includes('private-'), false);
  } finally { rmSync(control.root, { recursive: true, force: true }); }
});

void test('pinned native failing tests retain all three attempts and cannot become successful observations', async () => {
  const control = fixture(`test('private-failure',async()=>{throw new Error('private-assertion')});`);
  try {
    const result = await execute(control);
    assert.equal(result.result, 1, JSON.stringify(result.native));
    assert.ok(result.observation);
    assert.equal(result.observation.execution.processExitCode, 1);
    assert.equal(result.observation.execution.status, 'failed');
    assert.ok(result.observation.execution.tests.every((entry) => entry.outcome === 'unexpected'
      && entry.attempts.length === 3 && entry.attempts.every((attempt) => attempt.status === 'failed')));
    assert.equal(readFileSync(join(control.root, observationPath), 'utf8').includes('private-'), false);
  } finally { rmSync(control.root, { recursive: true, force: true }); }
});

void test('pinned native worker crashes remain visible across replacement-worker retry success', async () => {
  const control = fixture(`test('private-worker-crash',async({},info)=>{if(info.retry===0)process.exit(23)});`);
  try {
    const result = await execute(control);
    assert.equal(result.result, 0, JSON.stringify(result.native));
    for (const entry of result.observation.execution.tests) {
      assert.equal(entry.outcome, 'flaky');
      assert.deepEqual(entry.attempts.map((attempt) => attempt.status), ['failed', 'passed']);
      assert.notEqual(entry.attempts[0].workerIndex, entry.attempts[1].workerIndex);
    }
  } finally { rmSync(control.root, { recursive: true, force: true }); }
});

void test('pinned native declarations, expected failures and retry-time skips retain distinct semantics', async () => {
  const control = fixture(`test.skip('private-declared-skip',async()=>{});
    test('private-expected-failure',async()=>{test.fail();throw new Error('private-expected-error')});
    test('private-retry-skip',async({},info)=>{if(info.retry===0)throw new Error('private-first-error');test.skip(true,'private-later-skip')});`);
  try {
    const result = await execute(control);
    assert.equal(result.result, 0, JSON.stringify(result.native));
    assert.equal(result.observation.discovery.tests.filter((entry) => entry.declaredExpectedStatus === 'skipped').length, 2);
    const executed = result.observation.execution.tests;
    assert.equal(executed.filter((entry) => entry.outcome === 'expected' && entry.finalExpectedStatus === 'failed').length, 2);
    const retried = executed.filter((entry) => entry.outcome === 'flaky');
    assert.equal(retried.length, 2);
    for (const entry of retried) {
      assert.equal(entry.finalExpectedStatus, 'skipped');
      assert.deepEqual(entry.attempts.map((attempt) => [attempt.status, attempt.expectedStatus]), [['failed', 'passed'], ['skipped', 'skipped']]);
    }
  } finally { rmSync(control.root, { recursive: true, force: true }); }
});

void test('pinned native global teardown error is counted without serializing its text', async () => {
  const control = fixture(`test('mechanical global error control',async()=>{});`, '', { globalTeardown: true });
  try {
    const result = await execute(control);
    assert.equal(result.result, 1, JSON.stringify(result.native));
    assert.ok(result.observation);
    assert.equal(result.observation.execution.globalErrorCount, 1);
    assert.equal(result.observation.execution.status, 'failed');
    assert.equal(readFileSync(join(control.root, observationPath), 'utf8').includes('private-'), false);
  } finally { rmSync(control.root, { recursive: true, force: true }); }
});

void test('actual wrapper independently rejects throwing, failed-write, missing and duplicate reporter evidence', async () => {
  for (const [override, expectedNativeExit] of [
    [`onTestEnd(){throw new Error('synthetic reporter callback failure')}`, 1],
    [`onEnd(result){if(this.phase==='execution')throw new Error('synthetic reporter completion failure');super.onEnd(result)}`, 1],
    [`onEnd(result){if(this.phase==='execution')mkdirSync(join(this.directory,'execution.json'));super.onEnd(result)}`, 1],
    [`onEnd(result){if(this.phase==='discovery')super.onEnd(result)}`, 0],
    [`onTestEnd(test,result){super.onTestEnd(test,result);super.onTestEnd(test,result)}`, 0],
  ]) {
    const control = fixture(`test('mechanical evidence control',async()=>{});`, override);
    try {
      const result = await execute(control);
      assert.deepEqual(result.native.map((run) => run.status), [0, expectedNativeExit], JSON.stringify(result.native));
      assert.equal(result.result, 1); assert.equal(result.observation, null);
    } finally { rmSync(control.root, { recursive: true, force: true }); }
  }
});

void test('actual wrapper rejects empty discovery and missing, stale, changed or extra raw evidence', async () => {
  const empty = fixture('');
  try {
    const result = await execute(empty);
    assert.equal(result.result, 1); assert.deepEqual(result.calls, ['discovery']); assert.equal(result.observation, null);
  } finally { rmSync(empty.root, { recursive: true, force: true }); }
  for (const mutation of ['missing-begin', 'empty-attempts', 'wrong-session', 'changed-discovery', 'extra-file', 'private-field']) {
    const control = fixture(`test('mechanical evidence control',async()=>{});`);
    try {
      const result = await execute(control, (phase, env) => {
        if (phase !== 'execution') return;
        const directory = env.COGLATAS_FRONTEND_EVIDENCE_DIRECTORY;
        if (mutation === 'missing-begin') { rmSync(join(directory, 'execution-begin.json')); return; }
        if (mutation === 'extra-file') { writeFileSync(join(directory, 'extra.json'), '{}\n'); return; }
        const file = join(directory, mutation === 'changed-discovery' ? 'discovery.json' : 'execution.json');
        const value = JSON.parse(readFileSync(file, 'utf8'));
        if (mutation === 'empty-attempts') value.execution.tests[0].attempts = [];
        if (mutation === 'wrong-session') value.sessionId = 'f'.repeat(32);
        if (mutation === 'changed-discovery') value.tests[0].declaredExpectedStatus = 'skipped';
        if (mutation === 'private-field') value.execution.tests[0].error = 'private-canary';
        writeFileSync(file, JSON.stringify(value) + '\n');
      });
      assert.equal(result.result, 1); assert.equal(result.observation, null);
    } finally { rmSync(control.root, { recursive: true, force: true }); }
  }
});

void test('evidence failure preserves the original native test exit and never overwrites a public target', async () => {
  const control = fixture(`test('mechanical failure control',async()=>{throw new Error('private-failure')});`,
    `onEnd(result){if(this.phase==='discovery')super.onEnd(result)}`);
  try {
    const result = await execute(control);
    assert.equal(result.native.at(-1).status, 1); assert.equal(result.result, 1); assert.equal(result.observation, null);
  } finally { rmSync(control.root, { recursive: true, force: true }); }
});
