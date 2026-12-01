import { execFileSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { closeSync, constants, existsSync, fstatSync, lstatSync, mkdirSync, mkdtempSync, openSync,
  readSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, parse, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

export const staticSuiteFiles = Object.freeze([
  'tests/ui/angular-smoke.spec.ts',
  'tests/ui/core-workflow-localization.spec.ts',
  'tests/ui/penpot-responsive.spec.ts',
  'tests/ui/student-council-shell.spec.ts',
  'tests/ui/workspace-member-detail.spec.ts',
  'tests/ui/workspace-member-management.spec.ts',
  'tests/ui/student-council-files.spec.ts',
  'tests/ui/file-image-viewport.spec.ts',
  'tests/ui/workspace-needs-attention.spec.ts',
  'tests/ui/task-execution-source-policy-v2.spec.ts',
  'tests/ui/file-activity-version-history.spec.ts',
  'tests/ui/message-mobile-navigation.spec.ts',
  'tests/ui/message-search-filters.spec.ts',
  'tests/ui/message-actions.spec.ts',
  'tests/ui/audit-claims-evidence.spec.ts',
  'tests/ui/audit-accessibility.spec.ts',
  'tests/ui/message-thread-context.spec.ts',
  'tests/ui/student-council-group-dm.spec.ts',
  'tests/ui/group-entry-workspace.spec.ts',
  'tests/ui/student-council-workspace-channels.spec.ts',
  'tests/ui/conversation-read.spec.ts',
  'tests/ui/web-wave-local-workbench.spec.ts',
  'tests/ui/message-follow-ups.spec.ts',
  'tests/ui/app.spec.ts',
]);

export const observationPath = 'artifacts/frontend-execution/observation.json';
export const evidenceByteLimit = 8 * 1024 * 1024;
export const evidenceProjects = Object.freeze(['chromium-desktop', 'chromium-mobile']);
const maximumCases = 4096;
const statuses = ['passed', 'failed', 'timedOut', 'skipped', 'interrupted'];
const outcomes = ['expected', 'unexpected', 'flaky', 'skipped'];
const rawNames = ['context.json', 'discovery.json', 'discovery-end.json', 'execution-begin.json', 'execution.json'].sort(compareCodeUnits);
const invalid = () => { throw new Error('Frontend execution evidence is invalid.'); };
const requireValue = (condition) => { if (!condition) invalid(); };
const integer = (value, min, max) => requireValue(Number.isSafeInteger(value) && value >= min && value <= max);
const equal = (left, right) => JSON.stringify(left) === JSON.stringify(right);
export const sha256 = (value) => createHash('sha256').update(value).digest('hex');
const digest = (value) => requireValue(typeof value === 'string' && /^[0-9a-f]{64}$/.test(value));
const sha = (value) => requireValue(typeof value === 'string' && /^[0-9a-f]{40}$/.test(value));
const utc = (value) => requireValue(typeof value === 'string' && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$/.test(value)
  && Number.isFinite(Date.parse(value)) && new Date(value).toISOString() === value);
const keys = (value, names) => requireValue(value !== null && typeof value === 'object' && !Array.isArray(value)
  && equal(Object.keys(value).sort(compareCodeUnits), [...names].sort(compareCodeUnits)));
const array = (value, min, max) => requireValue(Array.isArray(value) && value.length >= min && value.length <= max);
const enumValue = (value, allowed) => requireValue(allowed.includes(value));
const metadataKeys = ['sourceSha', 'frontendBuildSha', 'runId', 'runAttempt', 'jobKey'];

/** Preserve JavaScript's default UTF-16 code-unit order without locale-dependent sorting. */
export function compareCodeUnits(left, right) {
  const leftString = String(left), rightString = String(right);
  if (leftString === rightString) return 0;
  return leftString < rightString ? -1 : 1;
}

function validateMetadata(value) {
  keys(value, metadataKeys);
  sha(value.sourceSha); sha(value.frontendBuildSha);
  requireValue(value.frontendBuildSha === value.sourceSha);
  requireValue(typeof value.runId === 'string' && /^[1-9][0-9]{0,19}$/.test(value.runId));
  integer(value.runAttempt, 1, 100000);
  requireValue(typeof value.jobKey === 'string' && /^[A-Za-z_][A-Za-z0-9_-]{0,99}$/.test(value.jobKey));
}

function safeDirectories(path, create = false) {
  const absolute = resolve(path), root = parse(absolute).root;
  let current = root;
  for (const part of absolute.slice(root.length).split(/[\\/]/).filter(Boolean)) {
    current = join(current, part);
    if (create && !existsSync(current)) mkdirSync(current, { mode: 0o700 });
    const stats = lstatSync(current);
    requireValue(stats.isDirectory() && !stats.isSymbolicLink());
  }
}

/** Acquire one bounded regular-file snapshot, including same-inode growth checks. */
export function readBoundedFile(file, limit = evidenceByteLimit) {
  safeDirectories(dirname(file));
  const before = lstatSync(file);
  requireValue(before.isFile() && !before.isSymbolicLink() && before.size > 0 && before.size <= limit);
  const fd = openSync(file, constants.O_RDONLY | constants.O_NONBLOCK | (constants.O_NOFOLLOW ?? 0));
  try {
    const current = fstatSync(fd);
    requireValue(current.isFile() && current.dev === before.dev && current.ino === before.ino && current.size === before.size);
    const bytes = Buffer.alloc(limit + 1);
    let length = 0, count;
    while (length < bytes.length && (count = readSync(fd, bytes, length, bytes.length - length, null)) !== 0) length += count;
    const after = fstatSync(fd);
    requireValue(length === before.size && length <= limit && after.size === before.size && after.mtimeMs === before.mtimeMs);
    return bytes.subarray(0, length);
  } finally { closeSync(fd); }
}

export function readEvidenceJson(file) {
  const bytes = readBoundedFile(file), text = bytes.toString('utf8'), value = JSON.parse(text);
  // The owned writers use this single representation. This also rejects duplicate
  // JSON keys, invalid UTF-8, trailing data and padded/truncated input.
  requireValue(Buffer.from(JSON.stringify(value) + '\n').equals(bytes));
  return value;
}

export function writeEvidenceJson(file, value) {
  safeDirectories(dirname(file));
  const bytes = Buffer.from(JSON.stringify(value) + '\n');
  requireValue(bytes.length <= evidenceByteLimit);
  writeFileSync(file, bytes, { flag: 'wx', mode: 0o600 });
}

export function expectedMetadata(repoRoot = process.cwd(), env = process.env) {
  const git = (...args) => execFileSync('/usr/bin/git', args, { cwd: repoRoot, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  const sourceSha = git('rev-parse', 'HEAD');
  requireValue(sourceSha === env.GITHUB_SHA && !git('status', '--porcelain', '--untracked-files=no'));
  const stamp = readBoundedFile(join(repoRoot, 'artifacts/ci/frontend-build-sha'), 41).toString('utf8');
  requireValue(stamp === sourceSha || stamp === sourceSha + '\n');
  requireValue(/^[1-9][0-9]{0,5}$/.test(env.GITHUB_RUN_ATTEMPT ?? ''));
  const metadata = { sourceSha, frontendBuildSha: stamp.trim(), runId: env.GITHUB_RUN_ID,
    runAttempt: Number(env.GITHUB_RUN_ATTEMPT), jobKey: env.GITHUB_JOB };
  validateMetadata(metadata);
  return metadata;
}

/** This observation is available only for the unchanged full static CI invocation. */
export function assertStaticEvidenceInvocation(env, args = []) {
  requireValue(env.COGLATAS_FRONTEND_EXECUTION_EVIDENCE === '1' && args.length === 0 && !!env.CI);
  for (const [name, value] of Object.entries(env)) {
    if (/^COGLATAS_(PUBLIC_HTTPS|REAL_BACKEND|FUNCTIONAL|FCI04|COMPAT|ISSUE_683)/.test(name)) {
      requireValue(!value || value === '0' || value === 'false');
    }
  }
  for (const name of ['PLAYWRIGHT_GREP', 'PLAYWRIGHT_PROJECT', 'PLAYWRIGHT_SHARD', 'PLAYWRIGHT_WORKERS',
    'PLAYWRIGHT_RETRIES', 'PLAYWRIGHT_REPEAT_EACH', 'PWDEBUG']) requireValue(!env[name]);
  if (env.PLAYWRIGHT_BASE_URL) {
    const url = new URL(env.PLAYWRIGHT_BASE_URL);
    requireValue(url.protocol === 'http:' && ['127.0.0.1', 'localhost', '[::1]'].includes(url.hostname)
      && !url.username && !url.password && !url.search && !url.hash && url.pathname === '/');
  }
}

function validateContext(value) {
  keys(value, ['schemaVersion', 'sessionId', 'createdAtUtc', 'metadata']);
  requireValue(value.schemaVersion === 1 && /^[0-9a-f]{32}$/.test(value.sessionId));
  utc(value.createdAtUtc); validateMetadata(value.metadata);
  return value;
}

export function readReporterContext(env = process.env) {
  requireValue(['discovery', 'execution'].includes(env.COGLATAS_FRONTEND_EVIDENCE_PHASE));
  const directory = env.COGLATAS_FRONTEND_EVIDENCE_DIRECTORY;
  requireValue(typeof directory === 'string' && directory === resolve(directory));
  safeDirectories(directory);
  const stats = lstatSync(directory);
  requireValue((stats.mode & 0o077) === 0 && (!process.getuid || stats.uid === process.getuid()));
  return { directory, context: validateContext(readEvidenceJson(join(directory, 'context.json'))),
    phase: env.COGLATAS_FRONTEND_EVIDENCE_PHASE };
}

function validateIdentity(value) {
  digest(value.testIdSha256);
  enumValue(value.projectName, evidenceProjects);
  integer(value.repeatEachIndex, 0, 0);
}

export const identityKey = (value) => `${value.projectName}:${value.repeatEachIndex}:${value.testIdSha256}`;
const compareIdentity = (left, right) => identityKey(left) < identityKey(right) ? -1 : identityKey(left) > identityKey(right) ? 1 : 0;
const identityKeys = ['testIdSha256', 'projectName', 'repeatEachIndex'];
export function testIdentity(test) {
  requireValue(typeof test.id === 'string' && test.id.length > 0 && test.id.length <= 8192);
  const result = { testIdSha256: sha256(test.id), projectName: test.parent.project()?.name,
    repeatEachIndex: test.repeatEachIndex };
  validateIdentity(result);
  return result;
}

export function skipReasonDigests(annotations) {
  array(annotations, 0, 256);
  return annotations.filter((entry) => entry.type === 'skip' || entry.type === 'fixme').map((entry) => {
    requireValue(entry.description === undefined || typeof entry.description === 'string');
    requireValue((entry.description?.length ?? 0) <= 65536);
    return sha256(JSON.stringify([entry.type, entry.description ?? null]));
  }).sort(compareCodeUnits);
}

function validateDigests(value) {
  array(value, 0, 256);
  for (const item of value) digest(item);
  requireValue(equal(value, [...value].sort(compareCodeUnits)));
}

export function declaredTest(test) {
  return { ...testIdentity(test), declaredExpectedStatus: test.expectedStatus,
    declaredSkipReasonSha256s: skipReasonDigests(test.annotations) };
}

function validateRoster(value) {
  array(value, 1, maximumCases);
  const ids = new Set();
  for (const item of value) {
    keys(item, [...identityKeys, 'declaredExpectedStatus', 'declaredSkipReasonSha256s']);
    validateIdentity(item); enumValue(item.declaredExpectedStatus, statuses); validateDigests(item.declaredSkipReasonSha256s);
    requireValue(!ids.has(identityKey(item))); ids.add(identityKey(item));
  }
  requireValue(equal(value, [...value].sort(compareIdentity)));
  requireValue(evidenceProjects.every((project) => value.some((item) => item.projectName === project)));
}

export const sortedRoster = (tests) => tests.map(declaredTest).sort(compareIdentity);

export function settingsFromConfig(config) {
  const settings = { suiteFileCount: staticSuiteFiles.length, suiteFilesSha256: sha256(JSON.stringify(staticSuiteFiles)),
    projects: config.projects.map((project) => ({ name: project.name, retries: project.retries, repeatEach: project.repeatEach })),
    workers: config.workers, fullyParallel: config.fullyParallel };
  validateSettings(settings);
  return settings;
}

function validateSettings(value) {
  keys(value, ['suiteFileCount', 'suiteFilesSha256', 'projects', 'workers', 'fullyParallel']);
  requireValue(value.suiteFileCount === 24 && value.suiteFilesSha256 === sha256(JSON.stringify(staticSuiteFiles))
    && value.workers === 1 && value.fullyParallel === true);
  requireValue(equal(value.projects, evidenceProjects.map((name) => ({ name, retries: 2, repeatEach: 1 }))));
}

function validateBegin(value, context, kind) {
  keys(value, ['schemaVersion', 'sessionId', 'kind', 'observedAtUtc', 'settings', 'tests']);
  requireValue(value.schemaVersion === 1 && value.sessionId === context.sessionId && value.kind === kind);
  utc(value.observedAtUtc); requireValue(value.observedAtUtc >= context.createdAtUtc);
  validateSettings(value.settings); validateRoster(value.tests);
}

function validateDiscovery(context, directory) {
  const begin = readEvidenceJson(join(directory, 'discovery.json'));
  validateBegin(begin, context, 'discovery');
  const end = readEvidenceJson(join(directory, 'discovery-end.json'));
  keys(end, ['schemaVersion', 'sessionId', 'kind', 'completedAtUtc', 'status', 'globalErrorCount']);
  requireValue(end.schemaVersion === 1 && end.sessionId === context.sessionId && end.kind === 'discovery-end'
    && end.status === 'passed' && end.globalErrorCount === 0);
  utc(end.completedAtUtc); requireValue(end.completedAtUtc >= begin.observedAtUtc);
  return { begin, end };
}

function validateExecution(value, roster, earliest) {
  keys(value, ['startedAtUtc', 'completedAtUtc', 'durationMs', 'status', 'processExitCode', 'globalErrorCount', 'tests']);
  utc(value.startedAtUtc); utc(value.completedAtUtc);
  requireValue(value.startedAtUtc >= earliest && value.completedAtUtc >= value.startedAtUtc);
  requireValue(Number.isFinite(value.durationMs) && value.durationMs >= 0 && value.durationMs <= 86400000);
  enumValue(value.status, ['passed', 'failed', 'timedout', 'interrupted']);
  integer(value.processExitCode, 0, 255); integer(value.globalErrorCount, 0, maximumCases);
  array(value.tests, 1, maximumCases);
  requireValue(value.tests.length === roster.length && equal(value.tests, [...value.tests].sort(compareIdentity)));
  for (let index = 0; index < roster.length; index++) {
    const item = value.tests[index];
    keys(item, [...identityKeys, 'outcome', 'finalExpectedStatus', 'attempts']); validateIdentity(item);
    requireValue(identityKey(item) === identityKey(roster[index]));
    enumValue(item.outcome, outcomes); enumValue(item.finalExpectedStatus, statuses); array(item.attempts, 1, 3);
    for (let retry = 0; retry < item.attempts.length; retry++) {
      const attempt = item.attempts[retry];
      keys(attempt, ['retry', 'workerIndex', 'parallelIndex', 'status', 'expectedStatus', 'skipReasonSha256s', 'startedAtUtc', 'durationMs']);
      requireValue(attempt.retry === retry); integer(attempt.workerIndex, -1, maximumCases * 3);
      integer(attempt.parallelIndex, -1, 0); enumValue(attempt.status, statuses); enumValue(attempt.expectedStatus, statuses);
      validateDigests(attempt.skipReasonSha256s); utc(attempt.startedAtUtc);
      requireValue(attempt.startedAtUtc >= value.startedAtUtc && attempt.startedAtUtc <= value.completedAtUtc);
      requireValue(Number.isFinite(attempt.durationMs) && attempt.durationMs >= 0 && attempt.durationMs <= 86400000);
      if (attempt.workerIndex === -1) enumValue(attempt.status, ['skipped', 'interrupted']);
    }
    requireValue(item.attempts.at(-1).expectedStatus === item.finalExpectedStatus);
    // Playwright 1.64.1 TestCase.outcome uses the final expectedStatus for every
    // result, including a runtime skip on a later retry. Native controls check
    // this projection against the pinned implementation, not a mocked runner.
    let expectedCount = 0, unexpectedCount = 0, skippedCount = 0;
    for (const attempt of item.attempts) {
      if (attempt.status === 'interrupted') continue;
      if (attempt.status === 'skipped') {
        if (item.finalExpectedStatus === 'skipped') skippedCount++;
      } else if (attempt.status === item.finalExpectedStatus) expectedCount++;
      else unexpectedCount++;
    }
    const observedOutcome = expectedCount === 0 && unexpectedCount === 0 ? 'skipped'
      : unexpectedCount === 0 ? 'expected' : expectedCount === 0 && skippedCount === 0 ? 'unexpected' : 'flaky';
    requireValue(item.outcome === observedOutcome);
  }
  if (value.status === 'passed') requireValue(value.globalErrorCount === 0 && value.tests.every((item) => item.outcome !== 'unexpected'));
  if (value.processExitCode === 0) requireValue(value.status === 'passed');
}

/** Validate and return a detached, closed snapshot; counts alone never establish identity. */
export function validateObservation(value, expected) {
  keys(value, ['schemaVersion', 'scope', 'purpose', 'producerAttestation', 'requiredCheckQualified', ...metadataKeys,
    'sessionId', 'createdAtUtc', 'environment', 'settings', 'discovery', 'execution']);
  requireValue(value.schemaVersion === 1 && value.scope === 'STATIC_ANGULAR_FULL_SUITE' && value.purpose === 'OBSERVATION_ONLY'
    && value.producerAttestation === 'NOT_VERIFIED' && value.requiredCheckQualified === false);
  const metadata = Object.fromEntries(metadataKeys.map((key) => [key, value[key]]));
  validateMetadata(metadata);
  if (expected) { validateMetadata(expected); requireValue(equal(metadata, expected)); }
  requireValue(/^[0-9a-f]{32}$/.test(value.sessionId)); utc(value.createdAtUtc);
  keys(value.environment, ['platform', 'architecture', 'nodeVersion', 'playwrightVersion']);
  requireValue(value.environment.platform === 'linux' && ['x64', 'arm64'].includes(value.environment.architecture)
    && /^v\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(value.environment.nodeVersion) && value.environment.playwrightVersion === '1.64.1');
  validateSettings(value.settings);
  keys(value.discovery, ['startedAtUtc', 'completedAtUtc', 'rosterSha256', 'tests']);
  utc(value.discovery.startedAtUtc); utc(value.discovery.completedAtUtc);
  requireValue(value.discovery.startedAtUtc >= value.createdAtUtc && value.discovery.completedAtUtc >= value.discovery.startedAtUtc);
  validateRoster(value.discovery.tests);
  requireValue(value.discovery.rosterSha256 === sha256(JSON.stringify(value.discovery.tests)));
  validateExecution(value.execution, value.discovery.tests, value.discovery.completedAtUtc);
  return JSON.parse(JSON.stringify(value));
}

export function readAndValidateObservation(file, { repoRoot = process.cwd(), env = process.env } = {}) {
  const expected = expectedMetadata(repoRoot, env);
  const checked = validateObservation(readEvidenceJson(file), expected);
  requireValue(equal(expected, expectedMetadata(repoRoot, env)));
  return checked;
}

/** The wrapper, not the reporter, owns validation and public-file publication. */
export async function runWithExecutionEvidence({ repoRoot = process.cwd(), env = process.env, runPlaywright }) {
  let directory, exitCode = 1;
  try {
    assertStaticEvidenceInvocation(env);
    const metadata = expectedMetadata(repoRoot, env), output = join(repoRoot, observationPath);
    safeDirectories(dirname(output), true);
    requireValue(!existsSync(output));
    directory = mkdtempSync(join(tmpdir(), 'coglatas-frontend-evidence-'));
    const context = { schemaVersion: 1, sessionId: randomBytes(16).toString('hex'), createdAtUtc: new Date().toISOString(), metadata };
    writeEvidenceJson(join(directory, 'context.json'), context);
    const childEnv = { ...env, COGLATAS_FRONTEND_EVIDENCE_DIRECTORY: directory };
    const discoveryExit = await runPlaywright('discovery', { ...childEnv, COGLATAS_FRONTEND_EVIDENCE_PHASE: 'discovery' });
    integer(discoveryExit, 0, 255);
    if (discoveryExit !== 0) return discoveryExit;
    const discovery = validateDiscovery(context, directory);
    exitCode = await runPlaywright('execution', { ...childEnv, COGLATAS_FRONTEND_EVIDENCE_PHASE: 'execution' });
    integer(exitCode, 0, 255);
    requireValue(equal(readdirSync(directory).sort(compareCodeUnits), rawNames));
    requireValue(equal(readEvidenceJson(join(directory, 'context.json')), context));
    const confirmedDiscovery = validateDiscovery(context, directory);
    requireValue(equal(discovery, confirmedDiscovery));
    const begin = readEvidenceJson(join(directory, 'execution-begin.json'));
    validateBegin(begin, context, 'execution-begin');
    requireValue(equal(begin.settings, discovery.begin.settings) && equal(begin.tests, discovery.begin.tests)
      && begin.observedAtUtc >= discovery.end.completedAtUtc);
    const receipt = readEvidenceJson(join(directory, 'execution.json'));
    keys(receipt, ['schemaVersion', 'sessionId', 'kind', 'environment', 'execution']);
    requireValue(receipt.schemaVersion === 1 && receipt.sessionId === context.sessionId && receipt.kind === 'execution');
    keys(receipt.execution, ['startedAtUtc', 'completedAtUtc', 'durationMs', 'status', 'globalErrorCount', 'tests']);
    requireValue(receipt.execution.startedAtUtc <= begin.observedAtUtc && begin.observedAtUtc <= receipt.execution.completedAtUtc);
    const value = validateObservation({ schemaVersion: 1, scope: 'STATIC_ANGULAR_FULL_SUITE', purpose: 'OBSERVATION_ONLY',
      producerAttestation: 'NOT_VERIFIED', requiredCheckQualified: false, ...metadata,
      sessionId: context.sessionId, createdAtUtc: context.createdAtUtc, environment: receipt.environment,
      settings: begin.settings,
      discovery: { startedAtUtc: discovery.begin.observedAtUtc, completedAtUtc: discovery.end.completedAtUtc,
        rosterSha256: sha256(JSON.stringify(discovery.begin.tests)), tests: discovery.begin.tests },
      execution: { ...receipt.execution, processExitCode: exitCode } }, expectedMetadata(repoRoot, env));
    writeEvidenceJson(output, value);
    return exitCode;
  } catch {
    console.error('Frontend execution evidence validation failed; no observation may be published.');
    return exitCode || 1;
  } finally {
    if (directory) rmSync(directory, { recursive: true, force: true });
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try {
    requireValue(process.argv.length === 5 && process.argv[2] === 'validate' && process.argv[4] === '--json');
    process.stdout.write(JSON.stringify(readAndValidateObservation(resolve(process.argv[3]))) + '\n');
  } catch {
    console.error('Frontend execution observation validation failed.');
    process.exitCode = 1;
  }
}
