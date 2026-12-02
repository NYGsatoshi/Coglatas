import { createRequire } from 'node:module';
import { join } from 'node:path';
import { identityKey, readReporterContext, settingsFromConfig, skipReasonDigests,
  sortedRoster, testIdentity, writeEvidenceJson } from './frontend-execution-evidence.mjs';

const require = createRequire(import.meta.url);

/** Deliberately contains no test titles, error text, output, locations or attachments. */
export default class FrontendExecutionReporter {
  constructor() {
    const { directory, context, phase } = readReporterContext();
    this.directory = directory;
    this.context = context;
    this.phase = phase;
    this.attempts = new Map();
    this.globalErrorCount = 0;
  }

  onBegin(config, suite) {
    this.suite = suite;
    this.startedAtUtc = new Date().toISOString();
    const kind = this.phase === 'discovery' ? 'discovery' : 'execution-begin';
    writeEvidenceJson(join(this.directory, `${kind}.json`), {
      schemaVersion: 1, sessionId: this.context.sessionId, kind, observedAtUtc: this.startedAtUtc,
      settings: settingsFromConfig(config), tests: sortedRoster(suite.allTests()),
    });
  }

  onTestEnd(test, result) {
    if (this.phase !== 'execution') throw new Error('Unexpected discovery execution.');
    const key = identityKey(testIdentity(test)), attempts = this.attempts.get(key) ?? [];
    attempts.push({ retry: result.retry, workerIndex: result.workerIndex, parallelIndex: result.parallelIndex,
      status: result.status, expectedStatus: test.expectedStatus, skipReasonSha256s: skipReasonDigests(result.annotations),
      startedAtUtc: result.startTime.toISOString(), durationMs: result.duration });
    this.attempts.set(key, attempts);
  }

  onError() { this.globalErrorCount++; }

  onEnd(result) {
    const completedAtUtc = new Date().toISOString();
    if (this.phase === 'discovery') {
      writeEvidenceJson(join(this.directory, 'discovery-end.json'), {
        schemaVersion: 1, sessionId: this.context.sessionId, kind: 'discovery-end', completedAtUtc,
        status: result.status, globalErrorCount: this.globalErrorCount,
      });
      return;
    }
    const tests = this.suite.allTests().map((test) => ({ ...testIdentity(test), outcome: test.outcome(), finalExpectedStatus: test.expectedStatus,
      attempts: this.attempts.get(identityKey(testIdentity(test))) ?? [] }));
    tests.sort((left, right) => identityKey(left) < identityKey(right) ? -1 : identityKey(left) > identityKey(right) ? 1 : 0);
    writeEvidenceJson(join(this.directory, 'execution.json'), {
      schemaVersion: 1, sessionId: this.context.sessionId, kind: 'execution',
      environment: { platform: process.platform, architecture: process.arch, nodeVersion: process.version,
        playwrightVersion: require('@playwright/test/package.json').version },
      execution: { startedAtUtc: result.startTime.toISOString(), completedAtUtc, durationMs: result.duration,
        status: result.status, globalErrorCount: this.globalErrorCount, tests },
    });
  }

  printsToStdio() { return false; }
}
