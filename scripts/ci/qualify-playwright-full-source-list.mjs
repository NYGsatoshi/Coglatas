#!/usr/bin/env node
/**
 * PR-only source discovery via original Playwright 1.64 --list Reporter.
 * No browser is launched; this only attests the local test discovery inventory,
 * NEVER execution, disjoint shard union or GitHub producer artifact ownership.
 */
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { constants, openSync, readFileSync, writeFileSync, closeSync, fsyncSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const ROOT = path.resolve(fileURLToPath(new URL('../../', import.meta.url)));
const BRANCH = 'ci-opt/playwright-full-source-list-20261105';
const SHA = /^[0-9a-f]{40}$/;
const TEST_ID = /^[0-9a-f]{64}$/;
const ALLOWED_COUNT = 456;

// The reviewed split layout relocates, but does not replace, the original
// ordered 24-spec inventory. This is source discovery only, not an update
// to the separate applicability baseline or native execution qualification.
const SPLIT_RUNNER_SHA256 = '0ffc8202fffbdc74c91b665ff1c2e4600836e70cb40dab0fb6346e2748ce696f';
const SPLIT_OWNER_SHA256 = '0abdc1460cbcc8431a965a5bf06246c4307be1dfe27ba45a89c8f8f2868a0316';
const ORIGINAL_SPEC_ORDER_SHA256 = 'b99447e82cd6922b7aa5bb78095143c09067ff797ccc5114deb9d6d4c798cd56';
const SPLIT_OWNER = 'tests/ui/frontend-execution-evidence.mjs';
const SPLIT_IMPORT = "import { assertStaticEvidenceInvocation, runWithExecutionEvidence, staticSuiteFiles } from './frontend-execution-evidence.mjs';";
const sha256 = value => createHash('sha256').update(value).digest('hex');

/** Reject discovery using a fixed diagnostic code, without source or child output. */
const deny = value => { throw new Error('DISCOVERY_REFUSED:' + value); };

/** Extract literal specs only while the canonical full invocation remains unchanged. */
export function extractStaticSpecFiles(text, ownerText) {
  if (ownerText !== undefined) {
    if (typeof text !== 'string' || typeof ownerText !== 'string' ||
        text.length > 20000 || ownerText.length > 32768 ||
        !text.includes(SPLIT_IMPORT) ||
        sha256(text) !== SPLIT_RUNNER_SHA256 ||
        sha256(ownerText) !== SPLIT_OWNER_SHA256)
      deny('STATIC_INVOCATION_DRIFT');
    const matches = [...ownerText.matchAll(/^export const staticSuiteFiles = Object\.freeze\(\[\r?\n([\s\S]*?)^\]\);/gm)];
    if (matches.length !== 1) deny('STATIC_SELECTION_NOT_UNIQUE');
    const files = extractLiteralSpecLines(matches[0][1]);
    if (sha256(JSON.stringify(files)) !== ORIGINAL_SPEC_ORDER_SHA256)
      deny('STATIC_SELECTION_MUTATION');
    return files;
  }
  if (typeof text !== 'string' || !text.length || text.length > 20000)
    deny('BAD_SOURCE_FILE');
  const matches = [...text.matchAll(/^const staticSuiteFiles = \[\r?\n([\s\S]*?)^\];/gm)];
  if (matches.length !== 1) deny('STATIC_SELECTION_NOT_UNIQUE');
  const invocations = [...text.matchAll(/^    const child = spawn\(process\.execPath, \[\r?\n([\s\S]*?)^    \], \{/gm)];
  const expectedInvocation = [
    "playwrightCli, 'test', ...staticSuiteFiles, ...playwrightArgs,",
    '...staticPlaywrightWorkerArgs(process.env, playwrightArgs),',
    '...staticPlaywrightShardArgs(process.env, playwrightArgs),',
  ].join(' ');
  if (invocations.length !== 1 ||
      invocations[0][1].trim().replace(/\s+/g, ' ') !== expectedInvocation)
    deny('STATIC_INVOCATION_DRIFT');
  // Reject additional references that could mutate or alias the selected array.
  if ([...text.matchAll(/\bstaticSuiteFiles\b/g)].length !== 2)
    deny('STATIC_SELECTION_MUTATION');
  if ([...text.matchAll(/^const playwrightArgs = process\.argv\.slice\(2\);\r?$/gm)].length !== 1)
    deny('PASSTHROUGH_CONTRACT_DRIFT');
  return extractLiteralSpecLines(matches[0][1]);
}

function extractLiteralSpecLines(text) {
  const lines = text.trim().split(/\r?\n/);
  if (lines.length !== 24) deny('STATIC_SELECTION_SIZE');
  const seen = new Set();
  const paths = [];
  for (const [index, line] of lines.entries()) {
    const match = /^\s*'(tests\/ui\/[a-z0-9-]+\.spec\.ts)'(,?)\s*$/.exec(line);
    if (!match || (index < lines.length - 1 && match[2] !== ',') ||
        seen.has(match?.[1])) deny('INVALID_STATIC_SELECTION');
    paths.push(match[1]);
    seen.add(match[1]);
  }
  return paths;
}

/** Validate source-only metadata; this does not attest execution or producer ownership. */
export function verifySourceDiscovery(data, expectedSha, expectedCount = ALLOWED_COUNT) {
  if (!data || typeof data !== 'object' || Array.isArray(data) ||
      !SHA.test(expectedSha)) deny('SCHEMA');
  const keys = ['schema', 'suite', 'sourceSha', 'tests', 'rosterSha256',
                'artifactTrust', 'requiredCheckQualified', 'qualification'];
  if (Object.keys(data).sort().join('|') !== keys.sort().join('|') ||
      data.schema !== 'coglatas.playwright-source-discovery.v1' ||
      data.suite !== 'angular-static' || data.sourceSha !== expectedSha ||
      data.artifactTrust !== 'EXTERNAL_VERIFICATION_REQUIRED' ||
      data.requiredCheckQualified !== false ||
      data.qualification !== 'SOURCE_LIST_ONLY_NOT_EXECUTION_PROOF') {
    deny('UNTRUSTED_DISCOVERY');
  }
  if (!Array.isArray(data.tests) || data.tests.length !== expectedCount)
    deny('UNEXPECTED_TEST_COUNT');
  let last = '';
  for (const item of data.tests) {
    if (!item || typeof item !== 'object' || Array.isArray(item) ||
        Object.keys(item).sort().join('|') !== 'id|status' ||
        !TEST_ID.test(item.id) || item.id <= last ||
        !['passed', 'skipped'].includes(item.status)) {
      deny('NONCANONICAL_SOURCE_TESTS');
    }
    last = item.id;
  }
  const expected = createHash('sha256').update(JSON.stringify({
    sourceSha: data.sourceSha, suite: data.suite, tests: data.tests,
  })).digest('hex');
  if (data.rosterSha256 !== expected) deny('SOURCE_DIGEST');
  const declaredSkip = data.tests.filter(x => x.status === 'skipped').length;
  // --list observes declaration-time expectedStatus, not runtime test.skip().
  // A source-discovery receipt does not attest the 13 skips observed in the
  // original full Playwright execution. Never accept >13 declared skips here.
  if (expectedCount === ALLOWED_COUNT && declaredSkip > 13)
    deny('DECLARED_SKIP_EXCEEDS_BASELINE');
  return {
    cases: data.tests.length,
    declaredPass: data.tests.length - declaredSkip,
    declaredSkip,
    runtimeSkipAttestation: 'NOT_PERFORMED',
    digest: expected,
  };
}

/** Admit only the fixed Security PR trial and its exact checked-out revision. */
function requireContext(env) {
  if (env.COGLATAS_SOURCE_DISCOVERY_TRIAL !== '1' ||
      env.GITHUB_EVENT_NAME !== 'pull_request' ||
      env.GITHUB_BASE_REF !== 'SecurityTestImplimation' ||
      env.GITHUB_HEAD_REF !== BRANCH ||
      typeof env.GITHUB_SHA !== 'string' || !SHA.test(env.GITHUB_SHA) ||
      env.CI !== 'true' || env.GITHUB_ACTIONS !== 'true') {
    deny('UNAUTHORIZED_TRIAL_CONTEXT');
  }
  const git = spawnSync('git', ['rev-parse', 'HEAD'], {
    cwd: ROOT, encoding: 'utf8', timeout: 10000,
  });
  if (git.error || git.signal || git.status !== 0 ||
      git.stdout.trim() !== env.GITHUB_SHA) deny('SOURCE_CHECKOUT_MISMATCH');
}

/** Verify runner, config and selected specs against pinned Git blob bytes. */
export function verifyPinnedSourceFiles(root, sourceSha, selectedFiles, includeSplitOwner = false) {
  if (typeof sourceSha !== 'string' || !SHA.test(sourceSha) ||
      !Array.isArray(selectedFiles) || selectedFiles.length < 1 ||
      selectedFiles.length > 24 || new Set(selectedFiles).size !== selectedFiles.length ||
      selectedFiles.some(file => typeof file !== 'string' ||
        !/^tests\/ui\/[a-z0-9-]+\.spec\.ts$/.test(file)))
    deny('SOURCE_CONTENT_MISMATCH');
  for (const file of ['tests/ui/run-angular-playwright.mjs', 'playwright.config.ts',
                      ...(includeSplitOwner ? [SPLIT_OWNER] : []), ...selectedFiles]) {
    const pinned = spawnSync('git', ['show', sourceSha + ':' + file], {
      cwd: root, encoding: null, timeout: 15000, maxBuffer: 1024 * 1024,
    });
    if (pinned.error || pinned.signal || pinned.status !== 0 ||
        !Buffer.isBuffer(pinned.stdout)) deny('SOURCE_CONTENT_MISMATCH');
    let current;
    try {
      current = readFileSync(path.join(root, file));
    } catch {
      deny('SOURCE_CONTENT_MISMATCH');
    }
    if (!current.equals(pinned.stdout)) deny('SOURCE_CONTENT_MISMATCH');
  }
}

/** Open the root through no-follow directory descriptors, rejecting symlink ancestors. */
function openPinnedRootDirectory(root) {
  // Linux CI only. Each component is opened relative to the previous stable
  // directory descriptor; no pathname-only lstat/open race is accepted.
  const flags = constants.O_RDONLY | constants.O_DIRECTORY | constants.O_NOFOLLOW;
  let fd = -1;
  try {
    fd = openSync('/', flags);
    for (const segment of path.resolve(root).split(path.sep).filter(Boolean)) {
      const next = openSync('/proc/self/fd/' + fd + '/' + segment, flags);
      closeSync(fd);
      fd = next;
    }
    return fd;
  } catch {
    if (fd >= 0) closeSync(fd);
    deny('UNSAFE_OUTPUT_PARENT');
  }
}

/** Exclusively persist a previously validated roster under pinned Linux parent handles. */
export function persistNonpublishingRoster(data, root = ROOT) {
  if (process.platform !== 'linux' ||
      !constants.O_NOFOLLOW || !constants.O_DIRECTORY)
    deny('UNSUPPORTED_SAFE_OUTPUT_PLATFORM');
  const dirFlags = constants.O_RDONLY | constants.O_DIRECTORY | constants.O_NOFOLLOW;
  const writeFlags = constants.O_WRONLY | constants.O_CREAT |
    constants.O_EXCL | constants.O_NOFOLLOW;
  let rootFd = -1, artifactsFd = -1, ciFd = -1, outputFd = -1;
  try {
    rootFd = openPinnedRootDirectory(root);
    artifactsFd = openSync('/proc/self/fd/' + rootFd + '/artifacts', dirFlags);
    ciFd = openSync('/proc/self/fd/' + artifactsFd + '/ci', dirFlags);
    outputFd = openSync('/proc/self/fd/' + ciFd +
      '/playwright-source-discovery.json', writeFlags, 0o600);
    writeFileSync(outputFd, JSON.stringify(data) + '\n', { encoding: 'utf8' });
    fsyncSync(outputFd);
  } catch (error) {
    if (typeof error?.message === 'string' &&
        error.message.startsWith('DISCOVERY_REFUSED:')) throw error;
    deny('UNSAFE_OUTPUT_OR_WRITE');
  } finally {
    for (const fd of [outputFd, ciFd, artifactsFd, rootFd]) {
      if (fd >= 0) closeSync(fd);
    }
  }
}


/** List the original source suite, validate its finite receipt, then write it locally. */
export function runSourceDiscovery(env = process.env) {
  requireContext(env);
  const raw = readFileSync(path.join(ROOT, 'tests/ui/run-angular-playwright.mjs'), 'utf8');
  const split = raw.includes(SPLIT_IMPORT);
  const ownerText = split ? readFileSync(path.join(ROOT, SPLIT_OWNER), 'utf8') : undefined;
  const files = extractStaticSpecFiles(raw, ownerText);
  verifyPinnedSourceFiles(ROOT, env.GITHUB_SHA, files, split);
  const cli = path.join(ROOT, 'node_modules/@playwright/test/cli.js');
  const reporter = path.join(ROOT, 'tests/ui/playwright-full-source-list-reporter.mjs');
  const args = [cli, 'test', ...files, '--list', '--reporter=' + reporter];
  const child = spawnSync(process.execPath, args, {
    cwd: ROOT, encoding: 'utf8', timeout: 90000, maxBuffer: 1024 * 1024,
    env: {
      ...env,
      COGLATAS_SOURCE_DISCOVERY_LIST: '1',
      COGLATAS_SOURCE_DISCOVERY_SHA: env.GITHUB_SHA,
      COGLATAS_STATIC_PLAYWRIGHT_SHARD_AUTH: '0',
      COGLATAS_STATIC_PLAYWRIGHT_SHARD: '',
      COGLATAS_COMPAT_CRITICAL: '0',
      COGLATAS_REAL_BACKEND_SMOKE: '0',
      COGLATAS_PUBLIC_HTTPS_SMOKE: '0',
      PLAYWRIGHT_SKIP_BUILD: '1',
      CI: 'true',
    },
  });
  if (child.error) deny('CHILD_START_FAILED');
  if (child.signal) deny('CHILD_INTERRUPTED');
  if (child.status !== 0) {
    const allowed = new Set([
      'UNQUALIFIED_LIST', 'DUPLICATE_ONBEGIN', 'ONBEGIN_INVALID_CASES',
      'UNEXPECTED_TEST_EXECUTION', 'PLAYWRIGHT_GLOBAL_ERROR',
      'PLAYWRIGHT_LIST_STATUS_FAILED', 'REPORTER_OUTPUT_FAILED',
    ]);
    const marker = typeof child.stderr === 'string'
      ? /^COGLATAS_SOURCE_ROSTER_STATUS=([A-Z_]+)$/m.exec(child.stderr)?.[1]
      : undefined;
    deny(marker && allowed.has(marker)
      ? 'REPORTER_' + marker : 'CHILD_EXIT_NONZERO');
  }
  if (typeof child.stdout !== 'string' || child.stdout.length > 512 * 1024)
    deny('INVALID_REPORTER_BUFFER');
  let data;
  try {
    data = JSON.parse(child.stdout);
  } catch {
    deny('UNSANITIZED_REPORTER_STDOUT');
  }
  const stats = verifySourceDiscovery(data, env.GITHUB_SHA);
  verifyPinnedSourceFiles(ROOT, env.GITHUB_SHA, files, split);
  requireContext(env);
  persistNonpublishingRoster(data);
  return stats;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    const result = runSourceDiscovery();
    process.stdout.write('Playwright full-source discovery: cases=' + result.cases +
      ' declaredPass=' + result.declaredPass + ' declaredSkip=' + result.declaredSkip +
      ' runtimeSkipAttestation=' + result.runtimeSkipAttestation +
      ' rosterSha256=' + result.digest +
      ' qualification=SOURCE_LIST_ONLY_NOT_EXECUTION_PROOF\n');
  } catch (error) {
    // Only our fixed nonsecret error codes are printed, never raw test names,
    // Playwright stderr/stdout, filesystem paths, arguments or exception data.
    const code = typeof error?.message === 'string'
      ? /^DISCOVERY_REFUSED:([A-Z_]+)$/.exec(error.message)?.[1]
      : undefined;
    const approved = new Set([
      'BAD_SOURCE_FILE', 'STATIC_SELECTION_NOT_UNIQUE', 'STATIC_SELECTION_SIZE',
      'STATIC_INVOCATION_DRIFT', 'STATIC_SELECTION_MUTATION',
      'PASSTHROUGH_CONTRACT_DRIFT', 'SOURCE_CONTENT_MISMATCH',
      'INVALID_STATIC_SELECTION', 'SCHEMA', 'UNTRUSTED_DISCOVERY',
      'UNEXPECTED_TEST_COUNT', 'NONCANONICAL_SOURCE_TESTS', 'SOURCE_DIGEST',
      'SKIP_BASELINE_DRIFT', 'DECLARED_SKIP_EXCEEDS_BASELINE',
      'UNAUTHORIZED_TRIAL_CONTEXT',
      'SOURCE_CHECKOUT_MISMATCH', 'CHILD_START_FAILED', 'CHILD_INTERRUPTED',
      'CHILD_EXIT_NONZERO', 'INVALID_REPORTER_BUFFER',
      'UNSANITIZED_REPORTER_STDOUT', 'UNSAFE_OUTPUT_PARENT',
      'UNSUPPORTED_SAFE_OUTPUT_PLATFORM', 'UNSAFE_OUTPUT_OR_WRITE',
      'REPORTER_UNQUALIFIED_LIST',
      'REPORTER_DUPLICATE_ONBEGIN', 'REPORTER_ONBEGIN_INVALID_CASES',
      'REPORTER_UNEXPECTED_TEST_EXECUTION', 'REPORTER_PLAYWRIGHT_GLOBAL_ERROR',
      'REPORTER_PLAYWRIGHT_LIST_STATUS_FAILED', 'REPORTER_REPORTER_OUTPUT_FAILED',
    ]);
    process.stderr.write('Playwright full-source discovery refused: ' +
      (approved.has(code) ? code : 'UNQUALIFIED_SOURCE_OR_OUTPUT') + '\n');
    process.exitCode = 1;
  }
}
