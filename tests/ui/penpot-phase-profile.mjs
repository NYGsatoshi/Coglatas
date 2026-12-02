/** Bounded, observational timings; not a required-check verdict. */
const expectedCounts = Object.freeze({
  navigation: 17,
  accessibility: 6,
  fontReady: 26,
  layout: 26,
  screenshot: 26,
  attachments: 26,
});
const projectNames = ['chromium-desktop', 'chromium-mobile'];
const viewports = [[1536, 1024], [1366, 768], [768, 1024], [390, 844]];
const roundMs = value => Math.round(value * 1000) / 1000;
const valid = context =>
  typeof context.sourceSha === 'string' && /^[0-9a-f]{40}$/.test(context.sourceSha)
  && typeof context.runId === 'string' && /^[1-9][0-9]{0,19}$/.test(context.runId)
  && typeof context.runAttempt === 'string' && /^[1-9][0-9]{0,8}$/.test(context.runAttempt)
  && context.jobKey === 'frontend-test'
  && projectNames.includes(context.projectName)
  && viewports.some(([width, height]) => width === context.width && height === context.height)
  && Number.isInteger(context.retry) && context.retry >= 0 && context.retry <= 2;

/** One successful test case owns one aggregate. No browser data or titles. */
export function createPenpotPhaseProfile(context, now = () => performance.now()) {
  const enabled = context.enabled === true;
  const start = enabled ? now() : 0;
  const phases = Object.fromEntries(Object.keys(expectedCounts).map(key => [key, { count: 0, durationMs: 0 }]));
  let active = false;
  let incomplete = false;
  let finished = false;
  return {
    enabled,
    async measure(phase, operation) {
      if (!enabled) return operation();
      if (!Object.hasOwn(phases, phase) || active || finished) {
        incomplete = true;
        return operation();
      }
      active = true;
      const before = now();
      try {
        return await operation();
      } catch (error) {
        incomplete = true;
        throw error;
      } finally {
        const duration = now() - before;
        if (!Number.isFinite(duration) || duration < 0) incomplete = true;
        else {
          phases[phase].count++;
          phases[phase].durationMs += duration;
        }
        active = false;
      }
    },
    finish() {
      if (!enabled || active || finished) return null;
      finished = true;
      const elapsed = now() - start;
      const measured = Object.values(phases).reduce((sum, phase) => sum + phase.durationMs, 0);
      if (incomplete || !valid(context) || !Number.isFinite(elapsed) || elapsed < measured
        || elapsed > 90_000 || Object.entries(expectedCounts).some(([key, count]) => phases[key].count !== count)) return null;
      return {
        schemaVersion: 1, purpose: 'PENPOT_PHASE_OBSERVATION_ONLY',
        sourceSha: context.sourceSha, runId: context.runId, runAttempt: Number(context.runAttempt),
        jobKey: context.jobKey, projectName: context.projectName, width: context.width,
        height: context.height, retry: context.retry,
        durationMs: roundMs(elapsed), unmeasuredMs: roundMs(elapsed - measured),
        phases: Object.fromEntries(Object.entries(phases).map(([key, value]) => [
          key, { count: value.count, durationMs: roundMs(value.durationMs) },
        ])),
      };
    },
  };
}
