import { execFileSync } from 'node:child_process';
import { lstatSync, mkdirSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { readAndValidateObservation } from '../../tests/ui/frontend-execution-evidence.mjs';

const inputDirectory = 'artifacts/frontend-execution';
export const frontendExecutionOutputDirectory = 'artifacts/frontend-execution-validated';
const metadataKeys = ['sourceSha', 'runId', 'runAttempt', 'jobKey'];
const invalid = () => { throw new Error('Frontend execution observation collection failed.'); };

function requireDirectory(path) {
  const entry = lstatSync(path);
  if (!entry.isDirectory() || entry.isSymbolicLink()) invalid();
}

function requireAbsent(path) {
  try { lstatSync(path); } catch (error) {
    if (error.code === 'ENOENT') return;
    throw error;
  }
  invalid();
}

/** Publish only checked snapshots, including valid failures, never raw reporter data. */
export function collectFrontendExecution(repoRoot, env = process.env) {
  const root = resolve(repoRoot);
  const git = (...args) => execFileSync('/usr/bin/git', args, {
    cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'],
  }).trim();
  const sourceSha = git('rev-parse', 'HEAD');
  if (sourceSha !== env.GITHUB_SHA || git('status', '--porcelain', '--untracked-files=no')) invalid();
  const input = join(root, inputDirectory), output = join(root, frontendExecutionOutputDirectory);
  requireDirectory(join(root, 'artifacts'));
  requireDirectory(input);
  requireAbsent(output);

  // The Python process returns the same bounded snapshot it checked. Do not
  // validate a filename and subsequently copy unchecked replacement bytes.
  const lanes = JSON.parse(execFileSync('/usr/bin/python3', [
    '-B', join(root, 'scripts/ci/frontend_lane_evidence.py'),
    'validate', join(input, 'lanes.json'), '--json',
  ], { cwd: root, env, encoding: 'utf8', maxBuffer: 32768, stdio: ['ignore', 'pipe', 'pipe'] }));
  const browserLane = lanes.lanes.find((lane) => lane.name === 'frontend-playwright');
  let observation;
  if (browserLane) {
    observation = readAndValidateObservation(join(input, 'observation.json'), { repoRoot: root, env });
    if (metadataKeys.some((key) => observation[key] !== lanes[key])) invalid();
    // A successful Docker lane cannot hide a failed browser process. A failed
    // cleanup may legitimately follow a successful browser execution.
    if (browserLane.exitCode === 0 && observation.execution.processExitCode !== 0) invalid();
    if (Date.parse(observation.createdAtUtc) < Date.parse(browserLane.startedAtUtc)
      || Date.parse(observation.execution.completedAtUtc) > Date.parse(browserLane.completedAtUtc)) invalid();
  } else {
    requireAbsent(join(input, 'observation.json'));
  }
  if (git('rev-parse', 'HEAD') !== sourceSha || git('status', '--porcelain', '--untracked-files=no')) invalid();
  requireDirectory(join(root, 'artifacts'));
  requireAbsent(output);
  mkdirSync(output, { mode: 0o700 });
  writeFileSync(join(output, 'lanes.json'), JSON.stringify(lanes) + '\n', { flag: 'wx', mode: 0o600 });
  if (observation) {
    writeFileSync(join(output, 'observation.json'), JSON.stringify(observation) + '\n', { flag: 'wx', mode: 0o600 });
  }
  return { laneCount: lanes.lanes.length, discoveredTests: observation?.discovery.tests.length ?? 0,
    recordedAttempts: observation?.execution.tests.reduce((total, test) => total + test.attempts.length, 0) ?? 0 };
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try {
    if (process.argv.length !== 2) invalid();
    const result = collectFrontendExecution(process.cwd());
    console.log(`Frontend execution observations validated: lanes=${result.laneCount}, discovered=${result.discoveredTests}, attempts=${result.recordedAttempts}; observation only, no optimization qualification.`);
  } catch {
    console.error('Frontend execution observation collection failed; unvalidated data must not be uploaded.');
    process.exitCode = 1;
  }
}
