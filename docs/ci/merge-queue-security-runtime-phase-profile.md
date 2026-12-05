# MQ-05/MQ-06: bounded Security runtime phase observation

Refs #2450, #2451 and #2445. Observation candidate only, separate from the
held build-reuse #2504. Start from landed Main
`1f20b74fa8bc54725b5c3328c43033865eb3c787`, not an older reuse or scanner
experiment. No change to workflows, routing, gates, scanner settings, tests
executed by the runtime, role budgets, image builds or evidence ownership.
The earlier #1691 work is scoped to SecurityTestImplimation; this change does
not retarget or adopt that experiment.

## Why measure

The previous same-source #2504 consumer observations spent 767s and 1,168s
in the isolated runtime step. On the newer landed Main, [Main Security
144923316960](https://github.com/Coglatate/Coglatas/actions/runs/47297687517/job/144923316960)
succeeded, spending 1,637s of its 1,918s job in that step. The new Main has
different product and dependency inputs; this is not a matched comparison.
The shared parallel runner flushes each lane log after waiting for all
children, so GitHub's output timestamps cannot establish their real end
times. Do not infer a slow lane from log display order.

## Observation contract

The unchanged three lane commands execute their existing stages in order:

| Lane | Fixed stage inventory |
| --- | --- |
| core | prepare, sec03, sec05, aud02, cleanup |
| schemathesis | prepare, sec03, sec04, cleanup |
| zap | prepare, sec03, sec06, cleanup |

Only a hosted pull_request or merge_group security-scan invocation with
syntactically valid GITHUB_SHA, GITHUB_RUN_ID and GITHUB_RUN_ATTEMPT emits
phase records. Main push and ordinary local invocations retain the
unprofiled path. Linux /proc/uptime gives a common elapsed clock with
10ms resolution across the subprocesses; only offsets from the parent
origin are published. No absolute uptime, credentials, scanner targets,
request content, application data or arbitrary command output is added.
The existing job log retains the fixed records; no new artifact upload.

Each completed stage emits `MQ06_SECURITY_PHASE_PROFILE` with schema
version 1, reported source SHA, run, attempt, fixed job/lane/stage,
start_ms, end_ms and child exit. The external Bash stage remains separate;
its original status is returned to existing lane errexit and cleanup logic.
Cleanup retains its existing non-blocking policy; its recorded exit status
does not certify cleanup success. If the clock cannot be read or an interval
is invalid, emit a fixed incomplete marker where possible. Observation
failure does not change the test verdict. Failure/cancellation may yield a
partial roster; it is not a complete performance sample.

## Verify before drawing conclusions

Run `bash -n scripts/ci/run-security-runtime-parallel.sh` and
`python3 -B scripts/security/test-runtime-phase-profile.py`. The existing
security runtime-state contract also executes the new tests. The local
tests copy the actual runner and lane library and simulate only the leaf
stage: both event contexts, all 13 stages, six stage-failure cases, the
existing cleanup failure policy, and six ineligible contexts. They do not
run Docker or real scanners.

For hosted analysis, read the actual security-scan runtime-step log and
bind its job/run/attempt and reported source to service metadata and actual
checkout evidence. Require one complete record per expected lane/stage,
all exits zero (including cleanup for a complete timing sample), no
incomplete markers, valid intervals bounded by 90 minutes, ordered
nonoverlapping stages within each lane, and reconciliation to the enclosing
runtime-step interval allowing documented timestamp rounding and launch/
cleanup overhead. Do not use the test fixture log as actual evidence.
Measure the critical lane by actual offsets rather than sum of concurrent
lane times. Compare repeated source-bound runs with toolchain, workload,
artifact and runner observations. A record is telemetry, not independent
attestation or an acceptance gate. Existing hosted scanner outcomes,
sanitized evidence and six registered checks remain authoritative.

Keep Draft until independent review and actual hosted evidence. No causal
speedup is claimed. Revert the focused runner/test/documentation change if
observation is invalid or materially perturbs execution. Do not modify the
held reuse head, Main, queue settings, test selection or scanner budgets.
