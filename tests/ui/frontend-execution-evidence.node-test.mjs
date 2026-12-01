import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';
import { assertStaticEvidenceInvocation, compareCodeUnits, evidenceByteLimit, expectedMetadata, observationPath,
  readAndValidateObservation, readEvidenceJson, runWithExecutionEvidence, sha256, staticSuiteFiles,
  validateObservation, writeEvidenceJson } from './frontend-execution-evidence.mjs';

const source = resolve('.');
const timestamp = '2026-12-01T00:00:00.000Z';
const metadata = { sourceSha: 'a'.repeat(40), frontendBuildSha: 'a'.repeat(40), runId: '1234', runAttempt: 1, jobKey: 'frontend-test' };
const identity = (projectName) => ({ testIdSha256: sha256(projectName), projectName, repeatEachIndex: 0 });
const attempt = () => ({ retry: 0, workerIndex: 0, parallelIndex: 0, status: 'passed', expectedStatus: 'passed',
  skipReasonSha256s: [], startedAtUtc: timestamp, durationMs: 1 });
function observation() {
  const tests = ['chromium-desktop', 'chromium-mobile'].map((project) => ({ ...identity(project),
    declaredExpectedStatus: 'passed', declaredSkipReasonSha256s: [] }));
  return { schemaVersion: 1, scope: 'STATIC_ANGULAR_FULL_SUITE', purpose: 'OBSERVATION_ONLY', producerAttestation: 'NOT_VERIFIED',
    requiredCheckQualified: false, ...metadata, sessionId: 'b'.repeat(32), createdAtUtc: timestamp,
    environment: { platform: 'linux', architecture: 'x64', nodeVersion: process.version, playwrightVersion: '1.64.1' },
    settings: { suiteFileCount: 24, suiteFilesSha256: sha256(JSON.stringify(staticSuiteFiles)),
      projects: ['chromium-desktop', 'chromium-mobile'].map((name) => ({ name, retries: 2, repeatEach: 1 })), workers: 1, fullyParallel: true },
    discovery: { startedAtUtc: timestamp, completedAtUtc: timestamp, rosterSha256: sha256(JSON.stringify(tests)), tests },
    execution: { startedAtUtc: timestamp, completedAtUtc: timestamp, durationMs: 1, status: 'passed', processExitCode: 0,
      globalErrorCount: 0, tests: tests.map((entry) => ({ ...identity(entry.projectName), outcome: 'expected', finalExpectedStatus: 'passed', attempts: [attempt()] })) } };
}

function repository() {
  const root = mkdtempSync(join(tmpdir(), 'frontend-evidence-control-'));
  const git = (...args) => execFileSync('/usr/bin/git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  writeFileSync(join(root, '.gitignore'), 'artifacts/\n');
  git('init', '--quiet'); git('add', '.gitignore');
  git('-c', 'user.name=Control', '-c', 'user.email=control@example.test', 'commit', '--quiet', '-m', 'synthetic evidence fixture');
  const sha = git('rev-parse', 'HEAD');
  mkdirSync(join(root, 'artifacts/ci'), { recursive: true });
  writeFileSync(join(root, 'artifacts/ci/frontend-build-sha'), sha + '\n');
  const env = { ...process.env, CI: 'true', COGLATAS_FRONTEND_EXECUTION_EVIDENCE: '1',
    GITHUB_SHA: sha, GITHUB_RUN_ID: '1234', GITHUB_RUN_ATTEMPT: '1', GITHUB_JOB: 'frontend-test' };
  return { root, sha, env };
}

void test('canonical evidence ordering uses UTF-16 code units including numeric text and surrogate pairs', () => {
  const values = ['\ue000', '\ud83d\ude00', '\u00e9', 'e\u0301', 'a', 'Z', '2', '10', 'a'];
  assert.deepEqual(values.sort(compareCodeUnits), ['10', '2', 'Z', 'a', 'a', 'e\u0301', '\u00e9', '\ud83d\ude00', '\ue000']);
});

void test('closed observation preserves identities and separates discovery expectations from runtime skips', () => {
  const value = observation();
  const executed = value.execution.tests[0];
  executed.outcome = 'skipped';
  executed.finalExpectedStatus = 'skipped';
  Object.assign(executed.attempts[0], { status: 'skipped', expectedStatus: 'skipped', skipReasonSha256s: [sha256('synthetic-reason')] });
  const checked = validateObservation(value, metadata);
  assert.notEqual(checked, value);
  assert.equal(checked.discovery.tests[0].declaredExpectedStatus, 'passed');
  assert.equal(checked.execution.tests[0].attempts[0].status, 'skipped');
  assert.equal(checked.producerAttestation, 'NOT_VERIFIED');
  assert.equal(checked.requiredCheckQualified, false);
});

void test('unchanged totals cannot hide missing, substituted, duplicate or differently scoped identities', () => {
  const mutations = [
    (v) => { v.execution.tests.pop(); },
    (v) => { v.execution.tests[1] = structuredClone(v.execution.tests[0]); },
    (v) => { v.execution.tests[0].testIdSha256 = 'c'.repeat(64); },
    (v) => { v.execution.tests[0].projectName = 'webkit-mobile'; },
    (v) => { v.execution.tests[0].repeatEachIndex = 1; },
    (v) => { v.discovery.tests.reverse(); },
    (v) => { v.discovery.tests = []; v.execution.tests = []; },
    (v) => { v.discovery.tests[1] = structuredClone(v.discovery.tests[0]); },
  ];
  for (const mutate of mutations) { const value = observation(); mutate(value); assert.throws(() => validateObservation(value)); }
});

void test('missing, duplicated and malformed attempts cannot certify complete execution', () => {
  const mutations = [
    (v) => { v.execution.tests[0].attempts = []; },
    (v) => { v.execution.tests[0].attempts.push(attempt()); },
    (v) => { v.execution.tests[0].attempts[0].retry = 1; },
    (v) => { v.execution.tests[0].attempts[0].status = 'success'; },
    (v) => { v.execution.tests[0].attempts[0].workerIndex = -1; },
    (v) => { v.execution.tests[0].attempts[0].parallelIndex = 1; },
    (v) => { v.execution.tests[0].attempts[0].durationMs = Infinity; },
    (v) => { v.execution.tests[0].outcome = 'flaky'; },
    (v) => { v.execution.tests[0].outcome = 'skipped'; },
    (v) => { v.execution.status = 'failed'; },
    (v) => { v.execution.globalErrorCount = 1; },
    (v) => { v.execution.tests[0].outcome = 'unexpected'; },
    (v) => { v.execution.completedAtUtc = '2020-01-01T00:00:00.000Z'; },
    (v) => { v.execution.tests[0].attempts[0].startedAtUtc = '2020-01-01T00:00:00.000Z'; },
  ];
  for (const mutate of mutations) { const value = observation(); mutate(value); assert.throws(() => validateObservation(value)); }
});

void test('all attempts survive retry-success and valid failed observations remain failures', () => {
  const value = observation();
  value.execution.tests[0].attempts[0].status = 'failed';
  value.execution.tests[0].attempts.push({ ...attempt(), retry: 1, workerIndex: 1 });
  value.execution.tests[0].outcome = 'flaky';
  assert.equal(validateObservation(value).execution.processExitCode, 0);
  value.execution.tests[0].attempts.at(-1).status = 'failed';
  value.execution.tests[0].outcome = 'unexpected';
  value.execution.status = 'failed'; value.execution.processExitCode = 23;
  assert.equal(validateObservation(value).execution.processExitCode, 23);
});

void test('final outcome must match every attempt rather than only the last result', () => {
  for (const mutation of ['hidden-retry', 'invented-flaky', 'wrong-final-expectation', 'invented-failure']) {
    const value = observation(), executed = value.execution.tests[0];
    executed.attempts.push({ ...attempt(), retry: 1, workerIndex: 1 });
    if (mutation === 'hidden-retry') executed.attempts[0].status = 'failed';
    if (mutation === 'invented-flaky') executed.outcome = 'flaky';
    if (mutation === 'wrong-final-expectation') executed.finalExpectedStatus = 'failed';
    if (mutation === 'invented-failure') {
      executed.outcome = 'unexpected'; value.execution.status = 'failed'; value.execution.processExitCode = 1;
    }
    assert.throws(() => validateObservation(value));
  }
});

void test('closed schemas reject private fields, forged qualification and changed suite policy', () => {
  for (const path of [[], ['environment'], ['settings'], ['settings', 'projects', 0], ['discovery'], ['discovery', 'tests', 0],
    ['execution'], ['execution', 'tests', 0], ['execution', 'tests', 0, 'attempts', 0]]) {
    const value = observation();
    let target = value; for (const key of path) target = target[key];
    target.privateText = 'private-canary';
    assert.throws(() => validateObservation(value));
  }
  const mutations = [
    (v) => { v.producerAttestation = 'VERIFIED'; },
    (v) => { v.requiredCheckQualified = true; },
    (v) => { v.settings.workers = 2; },
    (v) => { v.settings.projects[0].retries = 0; },
    (v) => { v.settings.suiteFileCount = 23; },
    (v) => { v.settings.suiteFilesSha256 = 'f'.repeat(64); },
    (v) => { v.environment.playwrightVersion = '1.1.1'; },
    (v) => { v.environment.platform = 'win32'; },
    (v) => { v.frontendBuildSha = 'f'.repeat(40); },
    (v) => { v.runId = 'private-canary'; },
  ];
  for (const mutate of mutations) { const value = observation(); mutate(value); assert.throws(() => validateObservation(value)); }
});

void test('full static invocation rejects selection arguments and conflicting protected modes before execution', () => {
  const env = { CI: 'true', COGLATAS_FRONTEND_EXECUTION_EVIDENCE: '1', PLAYWRIGHT_BASE_URL: 'http://127.0.0.1:4173' };
  assert.doesNotThrow(() => assertStaticEvidenceInvocation(env));
  for (const args of [['--grep', 'subset'], ['--project=chromium-desktop'], ['--workers=2'], ['--shard=1/2'], ['--list'], ['--update-snapshots']]) {
    assert.throws(() => assertStaticEvidenceInvocation(env, args));
  }
  for (const name of ['COGLATAS_PUBLIC_HTTPS_SMOKE', 'COGLATAS_REAL_BACKEND_SMOKE', 'COGLATAS_FUNCTIONAL_EVIDENCE',
    'COGLATAS_FCI04_ONLY', 'COGLATAS_COMPAT_CRITICAL', 'COGLATAS_ISSUE_683_EVIDENCE', 'PLAYWRIGHT_GREP', 'PWDEBUG']) {
    assert.throws(() => assertStaticEvidenceInvocation({ ...env, [name]: '1' }));
  }
  const nonLoopbackUrl = new URL(env.PLAYWRIGHT_BASE_URL);
  nonLoopbackUrl.hostname = 'backend';
  for (const url of ['https://example.test', nonLoopbackUrl.href, 'http://127.0.0.1:4173/?secret=canary']) {
    assert.throws(() => assertStaticEvidenceInvocation({ ...env, PLAYWRIGHT_BASE_URL: url }));
  }
  assert.throws(() => assertStaticEvidenceInvocation({ ...env, CI: '' }));
});

void test('one bounded JSON snapshot rejects truncation, duplicate keys, padding, symlinks and oversized input', () => {
  const root = mkdtempSync(join(tmpdir(), 'frontend-evidence-files-'));
  try {
    const path = join(root, 'input.json');
    writeEvidenceJson(path, observation());
    assert.deepEqual(readEvidenceJson(path), observation());
    assert.throws(() => writeEvidenceJson(path, observation()));
    for (const text of ['{', '{"a":1,"a":2}\n', JSON.stringify(observation()) + '\n{}',
      JSON.stringify(observation()) + ' \n', ' '.repeat(evidenceByteLimit + 1)]) {
      writeFileSync(path, text); assert.throws(() => readEvidenceJson(path));
    }
    writeFileSync(path, JSON.stringify(observation()) + '\n');
    symlinkSync(path, join(root, 'linked.json'));
    assert.throws(() => readEvidenceJson(join(root, 'linked.json')));
    mkdirSync(join(root, 'nested')); symlinkSync(join(root, 'nested'), join(root, 'linked-dir'), 'junction');
    writeEvidenceJson(join(root, 'nested/input.json'), observation());
    assert.throws(() => readEvidenceJson(join(root, 'linked-dir/input.json')));
    assert.throws(() => readEvidenceJson(join(root, 'nested')));
  } finally { rmSync(root, { recursive: true, force: true }); }
});

void test('metadata validation binds source, build stamp, run attempt and logical job without uploader claims', () => {
  const { root, sha, env } = repository();
  try {
    const expected = expectedMetadata(root, env);
    assert.deepEqual(expected, { ...metadata, sourceSha: sha, frontendBuildSha: sha });
    const value = { ...observation(), ...expected }, file = join(root, 'artifacts/input.json');
    writeEvidenceJson(file, value);
    assert.deepEqual(readAndValidateObservation(file, { repoRoot: root, env }), value);
    for (const [key, bad] of [['GITHUB_SHA', 'f'.repeat(40)], ['GITHUB_RUN_ID', '1235'], ['GITHUB_RUN_ATTEMPT', '2'],
      ['GITHUB_JOB', 'other-job'], ['GITHUB_RUN_ATTEMPT', '01'], ['GITHUB_RUN_ID', '']]) {
      assert.throws(() => readAndValidateObservation(file, { repoRoot: root, env: { ...env, [key]: bad } }));
    }
    const cli = spawnSync(process.execPath, [join(source, 'tests/ui/frontend-execution-evidence.mjs'), 'validate', file, '--json'],
      { cwd: root, env, encoding: 'utf8' });
    assert.equal(cli.status, 0); assert.deepEqual(JSON.parse(cli.stdout), value); assert.equal(cli.stderr, '');
    writeFileSync(join(root, 'artifacts/ci/frontend-build-sha'), 'f'.repeat(40) + '\n');
    assert.throws(() => readAndValidateObservation(file, { repoRoot: root, env }));
    writeFileSync(join(root, 'artifacts/ci/frontend-build-sha'), sha + '\n');
    writeFileSync(join(root, '.gitignore'), 'changed\n');
    assert.throws(() => readAndValidateObservation(file, { repoRoot: root, env }));
  } finally { rmSync(root, { recursive: true, force: true }); }
});

void test('stale public targets fail before discovery and safe existing shared directories are supported', async () => {
  const { root, env } = repository();
  try {
    mkdirSync(join(root, 'artifacts/frontend-execution'));
    writeFileSync(join(root, 'artifacts/frontend-execution/lanes.json'), '{}\n');
    writeFileSync(join(root, observationPath), '{}\n');
    let calls = 0;
    assert.equal(await runWithExecutionEvidence({ repoRoot: root, env, runPlaywright: () => { calls++; return 0; } }), 1);
    assert.equal(calls, 0);
    assert.equal(readFileSync(join(root, observationPath), 'utf8'), '{}\n');
    assert.equal(existsSync(join(root, 'artifacts/frontend-execution/lanes.json')), true);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

void test('actual runner rejects a focused invocation before helpers, build, server or artifacts', () => {
  const root = mkdtempSync(join(tmpdir(), 'frontend-evidence-selection-'));
  try {
    const result = spawnSync(process.execPath, [join(source, 'tests/ui/run-angular-playwright.mjs'), '--grep', 'private-canary'],
      { cwd: root, encoding: 'utf8', env: { ...process.env, CI: 'true', COGLATAS_FRONTEND_EXECUTION_EVIDENCE: '1' } });
    assert.equal(result.status, 1);
    assert.equal(existsSync(join(root, 'artifacts')), false);
    assert.equal((result.stdout + result.stderr).includes('private-canary'), false);
  } finally { rmSync(root, { recursive: true, force: true }); }
});
