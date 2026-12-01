# First merge queue baseline

This is the provisional MQ-02 observation package for `Coglatate/Coglatas`, target
branch `main`, covering **2026-12-01 04:00:00 through 05:00:00 UTC**, with an
exclusive end. Original workflow creation is scanned over the same interval.
It supports the first reproducible measurements under [#2447](https://github.com/Coglatate/Coglatas/issues/2447)
and [#2445](https://github.com/Coglatate/Coglatas/issues/2445).

The window precedes [the concurrency correction in #2496](https://github.com/Coglatate/Coglatas/pull/2496),
which merged at 05:46:37 UTC on the same date. That correction isolates distinct
queue candidates by SHA when GitHub reuses a queue ref. Use this package as an
observation before that correction. It cannot establish the correction's effect.

## Results and ranked follow-up

The fixed capture contains 177 workflow runs, 578 job records, 385 check runs,
12 PRs and 15 relevant queue/merge events. Of 284 runs discovered in the creation
window, 107 were outside the selected event/target scope: 60 PR runs, 27 pushes,
12 workflow-run events and eight dynamic events. The report has no data-quality
errors. API coverage retains the one policy-endpoint limitation described below.

| Measure | Observed value |
| --- | --- |
| Candidates | 7 distinct SHAs; 6 green, 1 failed; no additional attempts |
| Attributable landings | 3: #2330, #2492 and #2493; 3 per observed hour |
| Unjoined candidate groups | 4 |
| Queue episodes in the metric population | 4: 3 landed, 1 removed with an unknown group association |
| First-green time, p50 / p95 | 402 / 1,968 seconds (6 minutes 42 seconds / 32 minutes 48 seconds); 6 samples, 1 excluded |
| Queue wait, p50 / p95 | 129 / 431 seconds; 3 samples, 1 excluded |
| Time to land, p50 / p95 | 2,128 / 2,432 seconds; 3 samples, 1 excluded |
| Selected execution minutes | 953.516667 across 459 completed, non-skipped jobs |
| Cancelled / rerun execution minutes | 42.816667 / 0; subsets of the selected total |
| Execution minutes per observed landing | 317.838889, a cohort ratio rather than a per-PR lifetime cost |
| Boundary accounting | 12 clipped jobs; 75 skipped jobs; 44 jobs entirely outside the reporting window |

| Phase | Completed jobs counted | Execution minutes | Runner labels |
| --- | --- | --- | --- |
| Pull request | 230 | 486.983333 | `ubuntu-24.04` |
| Merge group | 154 | 199.466667 | `ubuntu-24.04` |
| Main push | 75 | 267.066667 | `ubuntu-24.04`, `ubuntu-latest`, `windows-latest`, `macos-latest` |

The full capture and report were replayed twice with identical bytes. An
independent calculation from unique job IDs and clipped intervals reproduced
all phase totals, the runner-label breakdown, cancelled minutes and the
representative landing below.

The PR review follow-up adds explicit original-run request instances and the
requests selected for each queue episode. Its 48-test suite covers missing
completed-rerun job scope, re-entry with the same SHA and ambiguous overlapping
enqueue events. Replaying this unchanged capture after those fixes preserves all
metric and runner-usage values above; only traceability fields and the analysis
revision change.

These observations rank follow-up measurements; they do not yet establish
recoverable savings or approve a workflow or queue-policy change.

| Rank | Observed evidence | Next measurement |
| --- | --- | --- |
| 1 | One group failed its `functional-fast` gate in [run 46574735463](https://github.com/Coglatate/Coglatas/actions/runs/46574735463). #2496 subsequently addressed candidate concurrency. PR execution also contributes 486.983333 minutes, the largest selected phase. | MQ-03: collect a comparable window after #2496, verify distinct candidates remain independent, and classify superseded PR execution. The 42.816667 cancelled minutes are an observed subset; recoverability requires cause and supersession evidence. |
| 2 | `frontend-test` is the latest required check for the two slowest successful candidates: 1,288 and 1,968 seconds to green. | MQ-05: profile frontend prerequisites, start delay, test execution and report upload on matched routes. Preserve discovered test identities and compare execution minutes as well as elapsed time. |
| 3 | Main pushes contribute 267.066667 minutes. The largest clipped step is [Main Security](https://github.com/Coglatate/Coglatas/actions/runs/46574168956/job/142394007014), at 2,275 seconds; Main Frontend and Qodana follow at 1,375 and 1,233 seconds. | MQ-08: trace landed-commit consumers and establish which work needs new evidence on the landed SHA before proposing deduplication. |

## Evidence package

| File | Purpose |
| --- | --- |
| [2026-12-01.capture.json](2026-12-01.capture.json) | Sanitized fixed API observations, registry and candidate workflow mappings. |
| [2026-12-01.report.json](2026-12-01.report.json) | Deterministic metric values, attribution, execution accounting and diagnostics. |
| [2026-12-01.report.md](2026-12-01.report.md) | Generated human-readable report. |
| [sampled-ruleset.json](sampled-ruleset.json) | Separate observation of the dedicated queue ruleset. |
| [empty-report.json](empty-report.json), [empty-report.md](empty-report.md) | Complete empty-window behavior, generated from the synthetic fixture. |

The initial unauthenticated capture stopped on a 403 and was retained separately
during verification. This fixed package uses authenticated GitHub connector GET
responses passed through the same `Collector` normalizer. Job, check and PR
responses were retained as returned. For exact-SHA workflow contents, the
connector returned source text; the transport adapter wrapped those verified
bytes in the Contents API's base64 envelope for the existing workflow parser.
Only the sanitized normalized capture is published. Its coverage metadata records
the transport and source-observation interval. Array records in the capture are
formatted one per line to keep the evidence diff manageable; a JSON round trip
verified that all values are identical to the normalizer output, and the reports
remain byte-identical after replay.

The connector does not support the effective branch-rules endpoint. That request
remains an explicit HTTP 400 collection error, and the report is incomplete for
that API scope. The replay therefore exits **2**. No missing policy response is
represented as an empty effective policy. The separate ruleset observation does
not replace that completeness error.

## Reproduce the fixed report

From the repository root, using the source revision that accompanies this report:

```sh
queue_replay_status=0
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --replay docs/verification/merge-queue-baseline/2026-12-01.capture.json \
  --json-out /tmp/queue-baseline.json \
  --markdown-out /tmp/queue-baseline.md || queue_replay_status=$?
test "$queue_replay_status" -eq 2
cmp /tmp/queue-baseline.json docs/verification/merge-queue-baseline/2026-12-01.report.json
cmp /tmp/queue-baseline.md docs/verification/merge-queue-baseline/2026-12-01.report.md
python3 -B scripts/ci/test-merge-queue-metrics.py
```

To reproduce the synthetic empty example:

```sh
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --replay scripts/ci/fixtures/merge-queue/empty.json \
  --json-out /tmp/queue-empty.json \
  --markdown-out /tmp/queue-empty.md
cmp /tmp/queue-empty.json docs/verification/merge-queue-baseline/empty-report.json
cmp /tmp/queue-empty.md docs/verification/merge-queue-baseline/empty-report.md
```

See the [collector guide](../../ci/merge-queue-metrics.md) for a live invocation,
snapshot fields, percentile formulas, partial-rerun rules and boundary treatment.

## Representative independently checked landing

[PR #2492](https://github.com/Coglatate/Coglatas/pull/2492) provides the
representative attributable episode already recorded by
[MQ-01](https://github.com/Coglatate/Coglatas/issues/2446#issuecomment-7301146544).
Its candidate and landed SHA are
`a4f06fa1e33f9ce155af61d93025bdbed57c39fa`.

| Observation | UTC time or derived value |
| --- | --- |
| Enqueue | 04:05:42 |
| First group workflow creation | 04:06:00 |
| Last required success, `functional-fast` | 04:12:57 |
| Queue landing | 04:13:21 |
| Queue wait | 18 seconds |
| Time to first green | 417 seconds |
| Time to land | 459 seconds |
| Group execution across five captured workflows | 1,301 seconds, or 21.683333 execution minutes; 22 completed non-skipped jobs from 25 unique job IDs |

The independent check used the raw run/job/check/timeline observations before
comparing the normalized report. Representative required workflow runs are
[PR CI](https://github.com/Coglatate/Coglatas/actions/runs/46573285103),
[Publication Readiness](https://github.com/Coglatate/Coglatas/actions/runs/46573285065)
and [API Performance](https://github.com/Coglatate/Coglatas/actions/runs/46573285097).
The [last required job](https://github.com/Coglatate/Coglatas/actions/runs/46573285103/job/142392158011)
preserves the six-check completion boundary.

## Sampled settings and comparison limits

At **2026-12-01 06:16:14 UTC**, the
[dedicated queue ruleset](https://github.com/Coglatate/Coglatas/rules/28357269)
was active and targeted exactly `refs/heads/main`, with no ref exclusions.
The sampled parameters were six concurrent entries to build, one minimum and
three maximum entries to land, `ALLGREEN`, `SQUASH`, a one-minute minimum-group
wait and a 180-minute check-response timeout. This is one ruleset observed after
the measurement window. Full effective-policy coverage and historical settings
are separate evidence requirements; the existing policy drift is tracked in
[MQ-07](https://github.com/Coglatate/Coglatas/issues/2452#issuecomment-7301070045).

The sample has the following limits:

- It covers one hour and a bounded original-run creation cohort. Earlier-created
  runs and their in-window reruns can be absent. A longer scan lookback is needed
  for broader execution coverage.
- The selected phases are PR events targeting `main`, merge-group events for
  `main`, and pushes to `main`. Queue-branch pushes, dynamic/workflow-run events
  and other target branches are outside these execution totals.
- Commit-to-PR and timeline evidence establish conservative joins. Missing
  associations and different squash SHAs remain visible and can undercount
  queue landings.
- Route outputs, queue depth/backlogged hours and cache hit/miss state are
  unavailable. Runner labels and observed jobs/steps are retained. Percentiles
  use nearest rank with explicit sample and exclusion counts.
- Job intervals are clipped to the window. Execution minutes describe runtime
  and do not apply billing rounding or pricing. Cost per landing divides the
  selected cohort's execution by attributable landings in that window.

MQ-02's longer live-baseline comparison remains open. The parent's ten-minute
required path, 30% cost reduction and two-to-three-times backlogged throughput
are targets for later matched comparisons. No improvement percentage is claimed
from this package.
