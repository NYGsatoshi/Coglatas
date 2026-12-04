/** Offline reference observation comparison; never a required-check verdict. */
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { compareCodeUnits, identityKey, readEvidenceJson, validateObservation } from '../../tests/ui/frontend-execution-evidence.mjs';

const METADATA = ['sourceSha', 'frontendBuildSha', 'runId', 'runAttempt', 'jobKey'];
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const requireValue = (condition) => {
  if (!condition) throw new Error('Invalid or non-independent observation pair.');
};

function checked(value, expected) {
  requireValue(expected && typeof expected === 'object' && !Array.isArray(expected)
    && Object.keys(expected).length === METADATA.length
    && METADATA.every((key) => Object.hasOwn(expected, key)));
  const metadata = Object.fromEntries(METADATA.map((key) => [key, expected[key]]));
  requireValue(metadata.jobKey === 'frontend-test');
  return validateObservation(value, metadata);
}

function counts(rows, key) {
  const result = {};
  for (const row of rows) result[row[key]] = (result[row[key]] ?? 0) + 1;
  return result;
}

function shape(test) {
  return { outcome: test.outcome, finalExpectedStatus: test.finalExpectedStatus,
    attempts: test.attempts.map(({ retry, status, expectedStatus, skipReasonSha256s }) =>
      ({ retry, status, expectedStatus, skipReasonSha256s })) };
}

function summary(value) {
  const tests = value.execution.tests;
  const attempts = tests.flatMap((item) => item.attempts);
  return { sourceSha: value.sourceSha, runId: value.runId, runAttempt: value.runAttempt,
    sessionId: value.sessionId, rosterSha256: value.discovery.rosterSha256,
    discovered: value.discovery.tests.length, executedRecords: tests.length,
    outcomes: counts(tests, 'outcome'), attemptStatuses: counts(attempts, 'status'),
    retries: attempts.length - tests.length,
    unexpected: tests.filter((item) => item.outcome === 'unexpected').length,
    flaky: tests.filter((item) => item.outcome === 'flaky').length,
    interrupted: attempts.filter((item) => item.status === 'interrupted').length,
    status: value.execution.status, processExitCode: value.execution.processExitCode,
    globalErrors: value.execution.globalErrorCount, browserDurationMs: value.execution.durationMs,
    discoveryDurationMs: Date.parse(value.discovery.completedAtUtc) - Date.parse(value.discovery.startedAtUtc) };
}

function adverse(s) {
  return s.status !== 'passed' || s.processExitCode !== 0 || s.globalErrors !== 0
    || s.unexpected !== 0 || s.flaky !== 0 || s.interrupted !== 0 || s.retries !== 0;
}

/**
 * The caller supplies independently retrieved expected checkout/run metadata.
 * This checks internal identity and status equality only, not the authority
 * of that metadata or of the producer. No success flag authorizes integration.
 */
export function compareObservations(reference, candidate, expected) {
  requireValue(expected && typeof expected === 'object' && !Array.isArray(expected)
    && Object.keys(expected).length === 2 && Object.hasOwn(expected, 'reference')
    && Object.hasOwn(expected, 'candidate'));
  const left = checked(reference, expected.reference);
  const right = checked(candidate, expected.candidate);
  requireValue(left.sessionId !== right.sessionId
    && (left.runId !== right.runId || left.runAttempt !== right.runAttempt));

  const before = new Map(left.discovery.tests.map((row) => [identityKey(row), row]));
  const after = new Map(right.discovery.tests.map((row) => [identityKey(row), row]));
  const beforeExec = new Map(left.execution.tests.map((row) => [identityKey(row), row]));
  const afterExec = new Map(right.execution.tests.map((row) => [identityKey(row), row]));
  const removed = [...before.keys()].filter((id) => !after.has(id)).sort(compareCodeUnits);
  const added = [...after.keys()].filter((id) => !before.has(id)).sort(compareCodeUnits);
  const common = [...before.keys()].filter((id) => after.has(id)).sort(compareCodeUnits);
  const declarationDrift = common.filter((id) => {
    const a = before.get(id), b = after.get(id);
    return a.declaredExpectedStatus !== b.declaredExpectedStatus
      || !same(a.declaredSkipReasonSha256s, b.declaredSkipReasonSha256s);
  });
  const executionDrift = common.filter((id) => !same(shape(beforeExec.get(id)), shape(afterExec.get(id))));
  const a = summary(left), b = summary(right);
  const sourceMatches = left.sourceSha === right.sourceSha;
  const environmentMatches = same(left.environment, right.environment);
  const settingsMatch = same(left.settings, right.settings);
  const shapeMatches = removed.length + added.length + declarationDrift.length + executionDrift.length === 0;
  const clean = !adverse(a) && !adverse(b);
  const status = !shapeMatches ? 'execution_drift' : !clean ? 'adverse_observation'
    : !sourceMatches || !environmentMatches || !settingsMatch ? 'unmatched_reference'
      : 'same_source_same_execution_shape';
  return { schemaVersion: 1, purpose: 'REFERENCE_OBSERVATION_COMPARISON_ONLY',
    status, sourceMatches, environmentMatches, settingsMatch, shapeMatches, clean,
    reference: a, candidate: b, removed, added, declarationDrift, executionDrift,
    observedBrowserDurationDeltaMs: b.browserDurationMs - a.browserDurationMs,
    producerAttestation: 'NOT_VERIFIED', causalSpeedupEstablished: false,
    requiredCheckQualified: false };
}

function main(args) {
  try {
    requireValue(args.length === 3);
    const result = compareObservations(readEvidenceJson(args[0]), readEvidenceJson(args[1]), readEvidenceJson(args[2]));
    process.stdout.write(JSON.stringify(result, null, 2) + '\n');
    return result.status === 'same_source_same_execution_shape' ? 0 : 2;
  } catch {
    process.stderr.write('Frontend reference comparison rejected; no comparison verdict emitted.\n');
    return 1;
  }
}
if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url)
  process.exitCode = main(process.argv.slice(2));
