# Merge queue monitoring and decision runbook

Status: draft implementation for [MQ-09](https://github.com/Coglatate/Coglatas/issues/2454), not final operational qualification. Parent: [#2445](https://github.com/Coglatate/Coglatas/issues/2445). This procedure depends on the MQ-02 collector in [#2499](https://github.com/Coglatate/Coglatas/pull/2499). See [collector contract](merge-queue-metrics.md) for schema, attribution, and exit codes.

## Ownership and inputs

A CI maintainer owns read-only collection and evidence reconciliation. A separately authorized repository administrator owns any reviewed ruleset change or rollback; do not grant that authority to this collector or to merge-group jobs. Use Python 3.10+, Ruby's standard YAML/JSON libraries for live collection, and the existing environment credential mechanism. Supply read access to Actions, Checks, Contents, PRs/timelines, and effective branch rules. Never store tokens or raw logs in reports.

Pin the collector source before comparing windows. The initial collector commit is `bc8a51b1ba3c06facd184f77ae3e3280d0f6a495`. Record both captured collector and replay analysis revisions, exact UTC intervals, scan starts, capture times, effective ruleset observation time, adopted changes and known runner capacity. Use a detached checkout or separate worktree, not a direct change to Main.

## Reproduce the two historical windows

The following bounded intervals reproduce the observation scopes from MQ-02 and the post-#2496 MQ-03 checkpoint. These are **historical, unmatched observations**, not a baseline/candidate trial for the unmerged MQ-03–MQ-06 changes. Live recapture can differ due to retention, newly visible timelines or policy changes; use the original sanitized captures for byte-identical replay.

```sh
git worktree add --detach /tmp/coglatas-mq-collector bc8a51b1ba3c06facd184f77ae3e3280d0f6a495
cd /tmp/coglatas-mq-collector
mkdir -p /tmp/mq-monitor/baseline /tmp/mq-monitor/post-2496
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --repository Coglatate/Coglatas --branch main \
  --from 2026-12-01T04:00:00Z --to 2026-12-01T05:00:00Z \
  --scan-from 2026-12-01T04:00:00Z \
  --snapshot-out /tmp/mq-monitor/baseline/capture.json \
  --json-out /tmp/mq-monitor/baseline/report.json \
  --markdown-out /tmp/mq-monitor/baseline/report.md
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --repository Coglatate/Coglatas --branch main \
  --from 2026-12-01T05:46:37Z --to 2026-12-01T06:46:37Z \
  --scan-from 2026-12-01T05:46:37Z \
  --snapshot-out /tmp/mq-monitor/post-2496/capture.json \
  --json-out /tmp/mq-monitor/post-2496/report.json \
  --markdown-out /tmp/mq-monitor/post-2496/report.md
```

Run each command independently and retain its exit code: 0 means no detected completeness errors in the requested scope, 2 means incomplete/conflicting evidence, and 1 means invalid or fatal processing. Do not discard an exit-2 report or silently count it as complete. For future comparisons use an earlier, justified scan start to cover boundary-crossing runs/episodes, preferably the same observation duration and matching route/runner/cache conditions. Use ended windows only.

Original inputs: [MQ-02 baseline](../verification/merge-queue-baseline/README.md) and [post-#2496 package](https://github.com/Coglatate/Coglatas/blob/4b754a13063b141a0915a451a0aa84b15643d1ff/docs/verification/merge-queue-post-2496/README.md). Replay their retained capture files using the pinned collector:

```sh
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --replay /absolute/path/to/original-capture.json \
  --json-out /tmp/mq-monitor/replay.json \
  --markdown-out /tmp/mq-monitor/replay.md
```

Compare with the original report using `cmp` for each output; do not overwrite retained originals. Archive sanitized captures, reports, output digests, source pin and run/check links in a reviewed verification directory or link them in #2445. Review immediately after an adopted change's first attributable landing, and again once a comparable backlogged cohort exists. Review immediately on a correctness incident.

## Reporting checklist

For each window retain:

- Observation completeness, earliest/latest timestamps, scan boundary, group/landing counts, unattributed episodes and exclusions, route mix, runner classes, cache conditions and available backlog evidence.
- Queue wait and time-to-land p50/p95, time-to-first-green p50/p95, candidate rebuilds, same-SHA retries, cancellations, timeout removals, and missing/stale or wrong-producer check evidence.
- Execution minutes by PR, merge-group, and Main push, plus total per attributable landing; include clipped boundaries and incomplete work. These are execution minutes, not billed minutes.
- Backlogged throughput only if backlog is independently observed. Show zero denominators as unavailable. Keep unmatched cohorts separate; the current collector does not capture route outputs, queue depth or cache hit/miss logs.
- Exact check provenance: all six registered contexts, successful applicable checks, app 15368, workflow/job and candidate SHA. A report's first-green observation does not override a subsequent failed result.

The baseline reported seven candidates (six green, one failed), three attributable landings, p50/p95 first green 402/1,968 s. The post-#2496 hour observed one candidate and one attributable landing, first green 1,561 s and 628.85 summed execution minutes across phases; an additional boundary landing is unattributed. Different sample sizes, route and conditions prohibit a causal speedup claim. Targets of ten minutes, 30% cost reduction and 2–3x backlogged throughput are evaluation targets only.

## Experiment ledger

Record actual matched observations and keep/revert decisions here or in a linked reviewed evidence package. Current states are provisional.

| Work package | Hypothesis / candidate | Evidence still required | Rollback reference |
| --- | --- | --- | --- |
| MQ-03 #2448 | #2496, #2500: isolate distinct candidate SHAs without losing PR supersession | Hosted overlapping candidate comparison, cancellation accounting | Focused revert of the affected concurrency change; preserve required gates |
| MQ-04 #2449 | #2501: conservative whole-group routing and fail-closed gates | Native group and matched route comparison | Restore safe routing or full applicable validation |
| MQ-05 #2450 | #2503: measure frontend test identities and timing before changing execution layout | Matched critical-path and failure-propagation evidence | Revert only observation or selected optimization; preserve suite |
| MQ-06 #2451 | #2504: verify same-run Security build reuse | Matched cold/warm, failure injection, independent review and native group; #2506 is separate dependency remediation | Restore independent Security build path using reviewed candidate revert |
| MQ-07 #2452 | One justified policy field trial or measured no-change | Effective rules, authorization, prior settings, before/after and reversal | Same-ID administrator procedure from MQ-07; no trial yet |
| MQ-08 #2453 | Remove only proven landed-Main duplicate work | Source-bound consumer mapping and matched phase comparison | Restore original Main producer/validation path |

Do not mark a row adopted merely because PR checks pass. Record immutable source, baseline/candidate capture IDs, scope, coverage controls, matched sample sizes, actual outcomes, tradeoffs, decision owner, and rollback evidence. Unmatched or absent data leaves the live comparison open.

## Operational response and replay exercises

- Confirmed wrong candidate/producer acceptance, omitted applicable validation, or erroneous cancellation of a live candidate: stop further enrollment of affected changes using the authorized maintainer process, retain the original evidence, identify affected SHAs/runs and use the reviewed rollback path. Do not bypass a check or reuse old success. Verify a fresh exact candidate.
- Missing or conflicting check evidence is an investigation blocker, not automatic proof of a product correctness incident. Reconcile independent event, job, check and timeline records before classification.
- Latency or cost regression: compare matched populations against the declared criterion and revert if unacceptable. Record both favorable and unfavorable evidence.
- Sparse/empty or incomplete collection: retain observations and explicit unknowns, do not promote unmeasured results.

Run the existing offline tests and replay healthy and empty fixtures:

```sh
python3 -B scripts/ci/test-merge-queue-metrics.py
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --replay scripts/ci/fixtures/merge-queue/landed.json \
  --json-out /tmp/mq-monitor/healthy.json --markdown-out /tmp/mq-monitor/healthy.md
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --replay scripts/ci/fixtures/merge-queue/empty.json \
  --json-out /tmp/mq-monitor/empty.json --markdown-out /tmp/mq-monitor/empty.md
```

Healthy should show one attributable landing and six successful registered checks; empty should show no observations and undefined ratios as unavailable. The added landing diagnostic evaluates the exact candidate using the collector's provenance evaluator with a cutoff **strictly before** the observed landing timestamp. This separates a failure before landing from a later rerun, and does not treat equal timestamps as proof of ordering. The original collector's attribution and cost metrics remain unchanged.

```sh
python3 -B scripts/ci/merge_queue_monitoring.py \
  --capture scripts/ci/fixtures/merge-queue/landed.json
python3 -B scripts/ci/merge_queue_monitoring.py \
  --capture scripts/ci/fixtures/merge-queue/empty.json
```

| Diagnostic status | Meaning | Exit |
| --- | --- | --- |
| observed_green_before_landing | Six registered checks observed successful before each attributed landing | 0 |
| no_landing_observed | No landing observed in the requested complete collection scope | 0 |
| investigation_required | Missing/ambiguous evidence, incomplete collection or unattributed landing | 2 |
| observed_non_green_landing | At least one attributed landing with failed or cancelled registered check evidence before landing | 3 |

Exit 1 denotes invalid input or fatal processing. Exit 0 does **not** authorize merging or establish full policy compliance. Verify actual event history, policy, required checks and evidence independently; do not infer a confirmed live correctness incident solely from a capture. Preserve the diagnostic output and exit status. The automated tests create a synthetic copy with a failed required job/check while the timeline still claims a landing, plus pre/post-landing retry, wrong/missing provenance, equal timestamps, different squash SHA and incomplete empty controls. Never alter retained live evidence. Hosted execution and independent review of these tests remain required before MQ-09 closure.


## Candidate churn and execution accounting

The monitoring JSON also reports `candidate_execution`, independent of the
landing-time diagnostic result. It joins unique job IDs to the exact workflow
run/attempt and candidate SHA, accounts for completed intervals clipped to
the selected window, retains cancelled/retry and incomplete lower-bound
minutes, and reconciles the sum to the collector's merge-group phase total.
PR and Main-push jobs (even with the same SHA) are not group execution.
The collector excludes verified inherited job aliases from actual execution
totals while retaining their original evidence records for checks. The
candidate rows expose the same alias ID pairs, duplicate minutes and
unresolved retry rows. Do not count the latter as complete evidence.

The first three observed targeted partial-retry runs (PR CI 46874193900,
46982883363, 47039876946) each relisted 16 completed earlier jobs with new
IDs/attempt numbers and exactly equal captured execution signatures. Their
duplicate full intervals sum to 3,322 + 1,182 + 3,700 = 8,204 seconds.
The first two repeated frontend consumers completed; the third Security
consumer was still executing at capture. These are PR observations, not
native group savings, billing, or evidence that any tests can be skipped.
The historical single-attempt merge-group cohort is unaffected.
The [selected hosted retry replay package](../verification/merge-queue-retry-accounting/README.md)
retains all 102 sanitized job rows and the existing analyzer's new regression
controls for the actual observed aliases, scope and incomplete execution.
A missing/mismatched binding or incomplete collection keeps attribution
unresolved; retain the unbound IDs and reconcile the capture. This is not
a claim that an unlanded candidate was obsolete or cancellable.

The observed 2026-12-02 candidate-creation cohort [06:11,06:20) UTC
contained 18 native PR CI runs, each with 17 job records in attempt 1 and
all completed successfully. Five exact candidate SHAs landed; the other
13 did not land as those exact SHAs in this cohort's completed observation.
Sum of completed non-skipped job intervals: 14,456 s on the five landed
candidates, 36,082 s on the other 13; 50,538 s total (842.3 min).
The other-candidate share is 71.4% of this single-workflow cohort.
The owner removed and re-enqueued the five PRs around 06:16–06:18 UTC;
earlier candidates kept running. This is a run-creation cohort including
full completion, not a window-clipped collector result, complete CI cost
or a proof of recoverable minutes. Do not extrapolate it to billing or
causal savings. Retain unchanged grouping and checks. Plan enrollment order
before adding PRs, avoid gratuitous removal/reordering, and compare a later
comparable stable-enrollment cohort. Do not cancel candidates from age,
branch-name prefix, apparent duplication or this report alone.


## Final landing and closeout

After adopted changes are integrated, capture one actual reviewed PR from enqueue to landed Main. Link PR, candidate SHA/ref, group run and attempt, six registered check-run URLs, applicable receipt evidence, final landed SHA and Main runs. If candidate and landed SHA differ, preserve both and verify the join rather than assuming tree equivalence transfers checks. Confirm effective rules and review policy. Publish the final matched comparison, keep/revert decisions and known residual gaps in #2445. Leave MQ-09 and the parent open until the actual landing and required decision evidence exist.
