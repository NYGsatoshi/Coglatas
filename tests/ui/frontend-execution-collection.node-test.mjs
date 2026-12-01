import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { collectFrontendExecution, frontendExecutionOutputDirectory } from '../../scripts/ci/collect-frontend-execution.mjs';
import { sha256, staticSuiteFiles } from './frontend-execution-evidence.mjs';

const source = resolve('.');
const inputDirectory = 'artifacts/frontend-execution';
const flags = ['FRONTEND_BUILD', 'FRONTEND_UNIT', 'FRONTEND_ARCHITECTURE', 'FRONTEND_LICENSE_GUARD', 'FRONTEND_STORYBOOK', 'FRONTEND_PLAYWRIGHT'];
const identity = (projectName) => ({ testIdSha256: sha256(projectName), projectName, repeatEachIndex: 0 });
const startedAtUtc = '2026-12-01T00:00:02.000Z';
const completedAtUtc = '2026-12-01T00:00:03.000Z';

function fixture(t, { browser = true, unit = false } = {}) {
  const root = mkdtempSync(join(tmpdir(), 'frontend-collection-control-'));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  mkdirSync(join(root, 'scripts/ci'), { recursive: true });
  copyFileSync(join(source, 'scripts/ci/frontend_lane_evidence.py'), join(root, 'scripts/ci/frontend_lane_evidence.py'));
  writeFileSync(join(root, '.gitignore'), 'artifacts/\n');
  const git = (...args) => execFileSync('/usr/bin/git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  git('init', '--quiet'); git('add', '.');
  git('-c', 'user.name=Control', '-c', 'user.email=control@example.test', 'commit', '--quiet', '-m', 'synthetic collection fixture');
  const sourceSha = git('rev-parse', 'HEAD');
  const metadata = { sourceSha, runId: '1234', runAttempt: 1, jobKey: 'frontend-test' };
  const selection = Object.fromEntries(flags.map((flag) => [flag, false]));
  selection.FRONTEND_PLAYWRIGHT = browser; selection.FRONTEND_UNIT = unit;
  const env = { ...process.env, GITHUB_SHA: sourceSha, GITHUB_RUN_ID: metadata.runId, GITHUB_RUN_ATTEMPT: '1', GITHUB_JOB: metadata.jobKey,
    ...Object.fromEntries(flags.map((flag) => [flag, String(selection[flag])])) };
  const selectedLanes = [...(unit ? ['frontend-unit'] : []), ...(browser ? ['frontend-playwright'] : [])];
  const lanes = { schemaVersion: 1, ...metadata, selection, selectedLanes, lanes: selectedLanes.map((name) => ({ name,
    startedAtUtc: '2026-12-01T00:00:00.000000Z', completedAtUtc: '2026-12-01T00:00:05.000000Z', durationMs: 5000, exitCode: 0 })) };
  const tests = ['chromium-desktop', 'chromium-mobile'].map((project) => ({ ...identity(project), declaredExpectedStatus: 'passed', declaredSkipReasonSha256s: [] }));
  const observation = { schemaVersion: 1, scope: 'STATIC_ANGULAR_FULL_SUITE', purpose: 'OBSERVATION_ONLY', producerAttestation: 'NOT_VERIFIED',
    requiredCheckQualified: false, sourceSha, frontendBuildSha: sourceSha, runId: metadata.runId, runAttempt: 1, jobKey: metadata.jobKey,
    sessionId: 'b'.repeat(32), createdAtUtc: '2026-12-01T00:00:00.500Z',
    environment: { platform: 'linux', architecture: 'x64', nodeVersion: process.version, playwrightVersion: '1.64.1' },
    settings: { suiteFileCount: 24, suiteFilesSha256: sha256(JSON.stringify(staticSuiteFiles)),
      projects: ['chromium-desktop', 'chromium-mobile'].map((name) => ({ name, retries: 2, repeatEach: 1 })), workers: 1, fullyParallel: true },
    discovery: { startedAtUtc: '2026-12-01T00:00:01.000Z', completedAtUtc: '2026-12-01T00:00:01.500Z', rosterSha256: sha256(JSON.stringify(tests)), tests },
    execution: { startedAtUtc, completedAtUtc, durationMs: 1000, status: 'passed', processExitCode: 0, globalErrorCount: 0,
      tests: tests.map((entry) => ({ ...identity(entry.projectName), outcome: 'expected', finalExpectedStatus: 'passed', attempts: [
        { retry: 0, workerIndex: 0, parallelIndex: 0, status: 'passed', expectedStatus: 'passed', skipReasonSha256s: [], startedAtUtc, durationMs: 10 },
      ] })) } };
  mkdirSync(join(root, inputDirectory), { recursive: true });
  mkdirSync(join(root, 'artifacts/ci'));
  writeFileSync(join(root, 'artifacts/ci/frontend-build-sha'), sourceSha + '\n');
  const write = () => {
    writeFileSync(join(root, inputDirectory, 'lanes.json'), JSON.stringify(lanes) + '\n');
    if (browser) writeFileSync(join(root, inputDirectory, 'observation.json'), JSON.stringify(observation) + '\n');
  };
  write();
  return { root, env, lanes, observation, write, output: join(root, frontendExecutionOutputDirectory) };
}

void test('host collection publishes exactly the validated timing and browser snapshots', (t) => {
  const f = fixture(t, { unit: true });
  assert.deepEqual(collectFrontendExecution(f.root, f.env), { laneCount: 2, discoveredTests: 2, recordedAttempts: 2 });
  assert.deepEqual(readdirSync(f.output).sort(), ['lanes.json', 'observation.json']);
  assert.deepEqual(JSON.parse(readFileSync(join(f.output, 'lanes.json'), 'utf8')), f.lanes);
  assert.deepEqual(JSON.parse(readFileSync(join(f.output, 'observation.json'), 'utf8')), f.observation);
  assert.throws(() => collectFrontendExecution(f.root, f.env));
});

void test('fixed native tools keep fake PATH git and python3 outside actual collection', (t) => {
  const f = fixture(t), bin = join(f.root, 'fake-bin'), marker = join(f.root, 'intercepted');
  mkdirSync(bin);
  for (const name of ['git', 'python3']) {
    writeFileSync(join(bin, name), '#!/bin/sh\n: > "$COGLATAS_FAKE_TOOL_MARKER"\nexit 99\n', { mode: 0o755 });
  }
  const result = spawnSync(process.execPath, [join(source, 'scripts/ci/collect-frontend-execution.mjs')], {
    cwd: f.root, encoding: 'utf8', env: { ...f.env, PATH: bin, COGLATAS_FAKE_TOOL_MARKER: marker },
  });
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.stderr, '');
  assert.equal(existsSync(marker), false);
  assert.deepEqual(JSON.parse(readFileSync(join(f.output, 'lanes.json'), 'utf8')), f.lanes);
  assert.deepEqual(JSON.parse(readFileSync(join(f.output, 'observation.json'), 'utf8')), f.observation);
});

void test('valid no-browser and build-only selections publish no invented browser coverage', (t) => {
  for (const unit of [true, false]) {
    const f = fixture(t, { browser: false, unit });
    rmSync(join(f.root, 'artifacts/ci/frontend-build-sha'));
    assert.deepEqual(collectFrontendExecution(f.root, f.env), { laneCount: Number(unit), discoveredTests: 0, recordedAttempts: 0 });
    assert.deepEqual(readdirSync(f.output), ['lanes.json']);
  }
});

void test('valid failed observations and cleanup failures remain failures in the published snapshot', (t) => {
  for (const browserFails of [true, false]) {
    const f = fixture(t);
    f.lanes.lanes[0].exitCode = 23;
    if (browserFails) {
      f.observation.execution.status = 'failed'; f.observation.execution.processExitCode = 23;
      f.observation.execution.tests[0].outcome = 'unexpected'; f.observation.execution.tests[0].attempts[0].status = 'failed';
    }
    f.write(); collectFrontendExecution(f.root, f.env);
    assert.equal(JSON.parse(readFileSync(join(f.output, 'lanes.json'), 'utf8')).lanes[0].exitCode, 23);
    assert.equal(JSON.parse(readFileSync(join(f.output, 'observation.json'), 'utf8')).execution.processExitCode, browserFails ? 23 : 0);
  }
});

void test('a successful lane cannot conceal a failed browser process', (t) => {
  const f = fixture(t);
  f.observation.execution.processExitCode = 1; f.write();
  assert.throws(() => collectFrontendExecution(f.root, f.env));
  assert.equal(existsSync(f.output), false);
});

void test('missing or unexpected browser records cannot satisfy selected lane ownership', (t) => {
  const missing = fixture(t);
  rmSync(join(missing.root, inputDirectory, 'observation.json'));
  assert.throws(() => collectFrontendExecution(missing.root, missing.env));
  const unexpected = fixture(t, { browser: false });
  writeFileSync(join(unexpected.root, inputDirectory, 'observation.json'), JSON.stringify(unexpected.observation) + '\n');
  assert.throws(() => collectFrontendExecution(unexpected.root, unexpected.env));
  for (const f of [missing, unexpected]) assert.equal(existsSync(f.output), false);
});

void test('source, run, attempt, logical job and lane selection are independently bound', (t) => {
  for (const [key, value] of [['GITHUB_SHA', 'f'.repeat(40)], ['GITHUB_RUN_ID', '1235'], ['GITHUB_RUN_ATTEMPT', '2'],
    ['GITHUB_JOB', 'other-job'], ['FRONTEND_UNIT', 'true'], ['FRONTEND_PLAYWRIGHT', 'false']]) {
    const f = fixture(t); f.env[key] = value;
    assert.throws(() => collectFrontendExecution(f.root, f.env), key);
    assert.equal(existsSync(f.output), false);
  }
  const f = fixture(t);
  f.observation.runId = '1235'; f.write();
  assert.throws(() => collectFrontendExecution(f.root, f.env));
  assert.equal(existsSync(f.output), false);
});

void test('browser observations must fall within the actual child lane interval', (t) => {
  for (const interval of ['late-start', 'early-end']) {
    const f = fixture(t);
    if (interval === 'late-start') f.lanes.lanes[0].startedAtUtc = '2026-12-01T00:00:01.000000Z';
    else f.lanes.lanes[0].completedAtUtc = '2026-12-01T00:00:02.500000Z';
    f.write(); assert.throws(() => collectFrontendExecution(f.root, f.env));
    assert.equal(existsSync(f.output), false);
  }
});

void test('malformed, duplicate-key, missing and extra timing records cannot publish', (t) => {
  for (const mutation of ['malformed', 'duplicate-key', 'missing-file', 'missing-lane', 'duplicate-lane', 'private-field']) {
    const f = fixture(t), file = join(f.root, inputDirectory, 'lanes.json');
    if (mutation === 'malformed') writeFileSync(file, '{');
    if (mutation === 'duplicate-key') writeFileSync(file, JSON.stringify(f.lanes).replace('"schemaVersion":1', '"schemaVersion":1,"schemaVersion":1') + '\n');
    if (mutation === 'missing-file') rmSync(file);
    if (mutation === 'missing-lane') { f.lanes.lanes.pop(); f.write(); }
    if (mutation === 'duplicate-lane') { f.lanes.lanes.push(f.lanes.lanes[0]); f.write(); }
    if (mutation === 'private-field') { f.lanes.privateText = 'private-canary'; f.write(); }
    assert.throws(() => collectFrontendExecution(f.root, f.env), mutation);
    assert.equal(existsSync(f.output), false);
  }
});

void test('source changes and unsafe input/output paths fail without replacement', (t) => {
  for (const mutation of ['dirty', 'input-link', 'lane-link', 'output-file', 'output-directory', 'output-link', 'dangling-output-link']) {
    const f = fixture(t);
    if (mutation === 'dirty') writeFileSync(join(f.root, '.gitignore'), 'changed\n');
    if (mutation === 'input-link') { rmSync(join(f.root, inputDirectory), { recursive: true }); symlinkSync(join(f.root, 'artifacts/ci'), join(f.root, inputDirectory)); }
    if (mutation === 'lane-link') { rmSync(join(f.root, inputDirectory, 'lanes.json')); symlinkSync(join(f.root, 'artifacts/ci/frontend-build-sha'), join(f.root, inputDirectory, 'lanes.json')); }
    if (mutation === 'output-file') writeFileSync(f.output, 'preserve-existing');
    if (mutation === 'output-directory') mkdirSync(f.output);
    if (mutation === 'output-link') symlinkSync(join(f.root, inputDirectory), f.output);
    if (mutation === 'dangling-output-link') symlinkSync(join(f.root, 'missing'), f.output);
    assert.throws(() => collectFrontendExecution(f.root, f.env), mutation);
    if (mutation === 'output-file') assert.equal(readFileSync(f.output, 'utf8'), 'preserve-existing');
    else if (!mutation.startsWith('output-')) assert.equal(existsSync(join(f.output, 'observation.json')), false);
  }
});

void test('the actual CLI succeeds with bounded counts and fails closed without exposing invalid input', (t) => {
  const f = fixture(t), script = join(source, 'scripts/ci/collect-frontend-execution.mjs');
  const run = () => spawnSync(process.execPath, [script], { cwd: f.root, env: f.env, encoding: 'utf8' });
  const success = run();
  assert.equal(success.status, 0); assert.equal(success.stderr, '');
  assert.match(success.stdout, /lanes=1, discovered=2, attempts=2; observation only/);
  rmSync(f.output, { recursive: true });
  writeFileSync(join(f.root, inputDirectory, 'lanes.json'), 'private-canary');
  const failure = run();
  assert.equal(failure.status, 1); assert.equal(failure.stdout, '');
  assert.doesNotMatch(failure.stderr, /private-canary/);
  assert.match(failure.stderr, /unvalidated data must not be uploaded/);
  assert.equal(existsSync(f.output), false);
});
