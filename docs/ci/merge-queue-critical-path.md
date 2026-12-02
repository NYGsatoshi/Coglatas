# Merge Queue critical path and frontend execution observations

## Decision and scope

[MQ-05 #2450](https://github.com/Coglatate/Coglatas/issues/2450) retains the
current production execution layout and adds an observation prerequisite.
The measured native candidate is frontend-bound, but the available historical
records do not justify changing workers, shards, scanner roles, or coverage.
There is no measured savings claim and no optimization qualification.

The [retained profile](../verification/merge-queue-critical-path/profile.md)
compares completed attempt 1 runs on 2026-12-01:

| Observation | Native merge group `46585859720` | Full PR #2501 `46620732958` |
| --- | ---: | ---: |
| Request to final required PR CI gate | 1,561 s | 1,821 s |
| Final required PR CI gate | frontend-test | security-scan |
| frontend-test job | 1,435 s | 1,038 s |
| Parallel frontend step | 1,388 s | 997 s |
| Playwright reporter duration | 21.9 min | 15.6 min |
| Security runtime parallel step | Skipped | 1,261 s |
| All 17 PR CI jobs, summed execution | 2,568 s | 4,726 s |

The native request-to-gate path includes its route and frontend producer.
Dependency-ready/start gaps include scheduling and orchestration; they do not
independently establish runner-capacity waiting. Summed job seconds are neither
CPU time nor GitHub billed minutes. The two routes have different immutable
heads and workloads, and are not matched before/after controls.

Both old browser logs contain 474 observed project/file/line/title identities,
461 passed and 13 skipped, with the same observed identity/status set. These
are **not canonical Playwright `TestCase.id` values**, a separate source
discovery roster, or authenticated attempt/producer evidence. No printed retry
markers is not proof that retries were impossible or completely captured.
The [profile package](../verification/merge-queue-critical-path/README.md)
retains every parsed identity and explains the source and comparison limits.

The apparent duplicate host root npm install cost only 1 second in the native
sample and 0 seconds at API precision in #2501. Removing it is not supported as
a meaningful critical-path improvement. Security already runs three isolated
runtime lanes; parallelizing roles inside a shared mutable runtime would need
separate isolation and scanner coverage proof. The explicit 100 ms browser
wait in the in-flight Project command regression observes the absence of a
duplicate POST and is not removed.

The [full PR backend job](https://github.com/Coglatate/Coglatas/actions/runs/46620732958/job/142551175658)
generated separate architecture and backend TRX reports and passed their
existing verification. Its log reports 12/12 architecture tests in 19.7248
seconds and 4,681/4,681 backend tests in 12.8833 minutes. The completed run's
21 retained artifacts do not include those raw TRX files, so this inspection
does not establish an independent backend identity or per-test timing audit.
No backend partition change is proposed from the log summaries.

## Preserved behavior

The [required-check policy](../../governance/policy.json) still requires
`build-test`, `frontend-test`, `security-scan`, `publication-readiness`,
`functional-fast`, and `performance-fast`. This change does not alter the
registry, queue settings, required-check identity, or routing policy.

The full static Angular invocation keeps its 24 source files, both Chromium
projects, `fullyParallel: true`, **one worker**, and **two CI retries**. Unit,
architecture, license, build and Storybook selection remains controlled by the
same six frontend execution flags. The existing build producer is reused;
build and Storybook remain disabled in the consumer helper when their producer
already owns that work. The three security runtime lanes and their cleanup
path are unchanged.

Group keyboard and Search drawer observations retain their separate ownership.
Existing browser failure artifacts remain separate from the new bounded
observations. Public-HTTPS, real-backend, Functional and compatibility entry
points are not enrolled in the static observation mode. In particular, the
public-HTTPS no-artifact policy remains intact.

The existing MVP-A accessibility guard follows the shared literal suite through
its explicit import and actual Playwright argument spread. Removing the import,
selected entry or invocation still fails the guard; its unique test-body,
accessibility assertion and mobile-viewport checks remain in force.

Current skip, expected-failure and retry-success semantics remain in force.
The observation records every available attempt and its outcome; it does not
introduce a fail-on-flaky or no-skips policy. A later optimization review may
reject skip/retry drift or require stricter qualification without treating a
complete observation as approval.

## Frontend lane timing contract

[run-frontend-parallel.sh](../../scripts/ci/run-frontend-parallel.sh) enables
timing only when `COGLATAS_FRONTEND_EXECUTION_EVIDENCE=1`. The default shared
library path does not add a writer, supervisor, or trap to security callers.
The opted-in helper requires all six flags below to be exactly `true` or
`false`; missing or malformed flags are failures.

| Flag | Selected lane |
| --- | --- |
| `FRONTEND_BUILD` | `frontend-build` |
| `FRONTEND_UNIT` | `frontend-unit` |
| `FRONTEND_ARCHITECTURE` | `frontend-static` |
| `FRONTEND_LICENSE_GUARD` | `frontend-static` |
| `FRONTEND_STORYBOOK` | `frontend-storybook` |
| `FRONTEND_PLAYWRIGHT` | `frontend-playwright` |

The fixed public file is `artifacts/frontend-execution/lanes.json`.
[frontend_lane_evidence.py](../../scripts/ci/frontend_lane_evidence.py)
accepts only these top-level fields:

| Field | Contract |
| --- | --- |
| `schemaVersion` | Integer `1` |
| `sourceSha` | Forty lowercase hexadecimal characters, equal to `GITHUB_SHA` and current Git HEAD |
| `runId` | Positive numeric string from `GITHUB_RUN_ID` |
| `runAttempt` | Positive integer from `GITHUB_RUN_ATTEMPT` |
| `jobKey` | Logical `GITHUB_JOB` key; not an authenticated numeric GitHub job ID |
| `selection` | Exactly the six flag names above, with boolean values |
| `selectedLanes` | Unique derived lane names in build/unit/static/Storybook/Playwright order |
| `lanes` | Exactly one record for each selected lane, in the same order |

Every lane record contains only `name`, `startedAtUtc`, `completedAtUtc`,
`durationMs`, and `exitCode`. UTC strings use microsecond precision; duration
is an integer calculated from the child supervisor's monotonic clock samples.
The interval surrounds the command and its EXIT cleanup, with small
instrumentation and process-start overhead. It is not reconstructed from the
parent's sequential waits or buffered log timestamps, nor does it split build,
setup and test work inside a lane. Exit codes are integers from 0 through 255.

The private per-invocation sidecars use an owned temporary directory. Start,
completion and public writes are exclusive; a stale target is not replaced.
The publisher compares the exact selected set with bounded completion records
and parent-observed wait statuses. Missing, duplicate, malformed or unexpected
records fail. An all-false flag set produces an explicit empty receipt, which
is needed for legitimate producer-only frontend routes; any selected work
requires its corresponding record.

A failed child still fails the source step. Valid records may retain failed
statuses, and a writer failure cannot convert the original child failure into
success. A missing receipt after an uncatchable termination is a validation
failure rather than a fabricated completion. No command, log body, arbitrary
environment field or credential is part of the public schema.

From the checked-out repository root, with the same six flag bindings and
`GITHUB_*` metadata as the execution step:

```bash
python3 -B scripts/ci/frontend_lane_evidence.py validate artifacts/frontend-execution/lanes.json --json
```

This command returns the normalized snapshot it actually validated on stdout.
Failures return nonzero with a generic error and no JSON. It rejects oversized
input, unknown/duplicate keys, symlinks and non-regular files. A collector must
consume the returned snapshot rather than validate a path and later copy
unvalidated replacement bytes.

## Full static Playwright observation

The same opt-in reaches the existing Docker runner. The static entry point
rejects focused CLI arguments, selection-changing environment overrides,
protected alternate modes and nonstandard static build roots before execution.
It performs a separate native Playwright `--list` discovery using the unchanged
24-file invocation, then executes that same invocation with the existing
reporters plus the bounded observation reporter.

[frontend-execution-evidence.mjs](../../tests/ui/frontend-execution-evidence.mjs)
owns validation and public publication. The reporter alone is insufficient:
[Playwright documents that reporter callback exceptions are swallowed](https://playwright.dev/docs/api/class-reporter#reporter-errors).
In the pinned 1.64.1 controls, the tested throwing callbacks and write failures
returned native exit code 1. Missing completion and duplicate-callback controls
could return native exit code 0, and the wrapper rejected them. The documented
warning does not imply that every callback exception exits successfully in
the pinned runner.
The wrapper separately verifies discovery, execution-begin and completion
records, rejects missing/inconsistent evidence, and propagates the real process
exit code. A complete record of a failed execution remains failed.

The fixed public file is `artifacts/frontend-execution/observation.json`.
Its closed top-level schema contains:

- `schemaVersion: 1`, `scope: STATIC_ANGULAR_FULL_SUITE`,
  `purpose: OBSERVATION_ONLY`, `producerAttestation: NOT_VERIFIED`, and
  `requiredCheckQualified: false`.
- `sourceSha`, `frontendBuildSha`, `runId`, `runAttempt`, and `jobKey`.
  Source SHA binds the clean checkout; the build SHA binds the existing source
  stamp. Neither is an independent authentication of the producer's archive.
- A fresh `sessionId` and `createdAtUtc`, plus observed Linux architecture,
  Node version and pinned Playwright package version.
- `settings`: suite file count and list digest, project/retry/repeat settings,
  worker count and fully-parallel setting.
- `discovery`: start/end times, roster digest and the full discovered roster.
- `execution`: start/end/duration, overall status, actual process exit code,
  global error count, and all test/attempt records.

An identity is the native `TestCase.id` digest (`testIdSha256`) together with
`projectName` and `repeatEachIndex`. Discovery retains declared expected status
and declared skip-reason digests. Execution retains each identity's final
expected status/outcome and every attempt's retry index, worker/parallel index,
status, expected status, runtime skip-reason digests, start time and duration.
The union and multiplicity must match discovery; unchanged totals alone cannot
substitute for identity equality. Digests permit comparison without publishing
test titles, paths, skip text, error messages, logs or attachments. A reason
digest is not approval of the reason or its source declaration.

The validator is bounded to 8 MiB and 4,096 cases. It enforces the unchanged
two projects, one worker, repeat count one and two retries, and retains up to
three attempts per identity. It records valid skips, expected failures and
retry-success outcomes rather than silently dropping early failures.

With the same checkout, source build stamp and run metadata:

```bash
node tests/ui/frontend-execution-evidence.mjs validate artifacts/frontend-execution/observation.json --json
```

This also emits only the validated snapshot. Missing discovery, invalid
identities, changed suite settings, reporter-write failure and incomplete
completion prevent publication. The raw private sidecars are removed after
the wrapper completes; they are not uploaded as general browser artifacts.

## Workflow collection and required upload

[collect-frontend-execution.mjs](../../scripts/ci/collect-frontend-execution.mjs)
runs after an attempted frontend execution, including a failed attempt. It
binds the same source/run/attempt/job and flag values, consumes the checked
timing snapshot, and requires the browser observation exactly when the browser
lane is selected. It rejects a browser observation for an unselected lane.
Browser metadata and its timing envelope must agree with the lane record;
a successful Docker lane cannot hide a failed browser process.

The collector writes only normalized `lanes.json` and, when selected,
`observation.json` to the fresh directory
`artifacts/frontend-execution-validated/`. The workflow uploads only those
checked files as `frontend-execution-observations`, with missing files treated
as an error and no `continue-on-error`. Valid failed observations can be retained
while the original frontend step remains failed. The source output directory
allows the two independent writers to coexist, and stale public targets are
rejected.

```bash
node scripts/ci/collect-frontend-execution.mjs
```

This Linux observation path uses `/usr/bin/git` for source checks and
`/usr/bin/python3` for the host timing validator, including the validator's
nested Git check. Those standard binaries must exist on the Ubuntu/Noble
runner. An actual collector control supplies a PATH containing only fake
executables and confirms that both validated snapshots are still collected.
Canonical string sorting uses an explicit UTF-16 code-unit comparator so
locale settings cannot change the established record ordering.

## Verification and qualification boundary

The focused timing tests execute real parallel Bash children in disposable Git
repositories with explicitly synthetic run metadata. They cover overlap,
wait-order independence, cleanup duration, early-command failure, child/supervisor
termination, duplicate/missing/malformed sidecars, observed exit-status agreement,
publication failure, stale files, strict flags, bounded input and unchanged
default callers. They are mechanical tests, not a native Merge Queue receipt.

The browser controls use the pinned actual Playwright runner with small local
synthetic tests, including runtime skips, retry-success, failures, worker crashes,
expected failures, global errors and real reporter/write failures. Schema tests
also check omitted/substituted/duplicated identities and attempts, altered
settings, stale metadata and unsafe input files. These controls do not run or
qualify the entire 24-file application suite.

Focused commands, after the existing reviewed root dependency installation:

```bash
python3 -B scripts/ci/test-frontend-lane-evidence.py
python3 -B scripts/ci/test-frontend-execution-workflow.py
python3 -B scripts/ci/verify-mvp-a-required-a11y-tests.py
python3 -B scripts/ci/test-mvp-a-required-a11y-tests.py
node --test tests/ui/frontend-execution-evidence.node-test.mjs tests/ui/frontend-execution-collection.node-test.mjs
node --test tests/ui/frontend-execution-reporter.node-test.mjs
```

The remaining adoption work includes a fresh native candidate's complete
receipts; independently authenticated producer job/artifact identity and
archive bytes; full Angular/Vitest and any changed scanner coverage; repeated
matched same-source reference/experiment runs; runner execution cost and
transfer overhead; and explicit skip/retry/failure qualification. The current
source/build stamp and logical job key do not discharge those requirements.
[Issue #1736](https://github.com/Coglatate/Coglatas/issues/1736) remains the
separate no-go boundary for adopting its optional sharding experiment.

This prerequisite adds discovery, validation and upload work. Its overhead
must be measured in later native runs; it does not claim to shorten time to
green. An earlier local pinned native control run took approximately 76 seconds
across 37 Playwright CLI processes, before the final configuration-policy
assertions were added and separately from the timing-helper and collector
controls. That is mechanical validation overhead, not an application
suite benchmark or a hosted step duration. The hosted contract-test interval
must be measured separately from the real frontend lane intervals.
Hardware-dependent API/DB numerical assurance remains suspended under
#1128 and receives no qualification credit from CI timing observations.

## Rollback

Revert the frontend workflow opt-in together with the new observation
collection/upload integration, or revert the evidence integration as a unit.
Do not change only the flag to zero while leaving a collector that requires
the new files: that combination correctly fails on missing evidence.

The helper's default path retains the previous frontend commands and security
orchestration. Rollback must preserve all six required checks, one browser
worker, two CI retries, the full file list, original producers, keyboard/Search
observations and failure-artifact handling. Historical profile data may remain
as a qualified observation; it is not converted into a successful optimization
result by either adoption or rollback.
