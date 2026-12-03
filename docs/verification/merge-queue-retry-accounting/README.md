# Selected hosted partial-retry execution evidence

Refs #2454 and #2508. These three files contain only the collector's existing
run, job and step metadata fields, plus source endpoint and independently
calculated comparison expectations. They preserve actual returned job IDs,
attempt numbers, head SHA, original timestamps, names, labels, results and
step metadata; they do not contain raw logs, credentials, scanner findings,
application payloads, or original full API responses. For the latest attempt
the run-level record uses the current run resource, just as the live
collector does; historical attempt records use the attempt endpoint.
The PR scope was checked against the live PR and run's pull_requests records.

| Run | PR base | Initial completed seconds | Actual new completed seconds | Inherited full interval seconds |
| --- | --- | ---: | ---: | ---: |
| [46874193900](https://github.com/Coglatate/Coglatas/actions/runs/46874193900/attempts/2) | main | 4,398 | 1,213 | 3,322 |
| [46982883363](https://github.com/Coglatate/Coglatas/actions/runs/46982883363/attempts/2) | ci/mq05-observation-comparison | 2,373 | 920 | 1,182 |
| [47039876946](https://github.com/Coglatate/Coglatas/actions/runs/47039876946/attempts/2) | main | 4,789 | incomplete | 3,700 |

Each attempt endpoint returned exactly 17 job records, 102 total records
across these three runs. Each repeat relisted 16 completed earlier jobs with
new IDs but identical captured execution fields. The new Security job
144133335733 was still executing at capture; retain the incomplete row and
do not invent a completion or capture timestamp. The regression cutoff is
2026-12-03T09:07:01Z; it includes all completed intervals used by the test,
and the Security job has no completed duration. These are selected PR
examples, not a complete repository capture, native merge-group cohort,
billing observation, or causal savings comparison. The stack-target PR is
not part of Main-scoped accounting.

The existing `test-merge-queue-metrics.py` suite now replays the actual
records with the existing analyzer. It checks 16 exact aliases per run,
actual re-execution cost, incomplete-job handling, Main vs stacked-PR scope,
deterministic page order, and a disposable changed-step negative control.
Main-scoped selected completed execution is 10,400 seconds; 7,022 duplicate
interval seconds are excluded, not saved. No merge-group landing or
runner-minutes-per-landing metric may be inferred from this package.

The fixtures are retained in Git, not fetched again during ordinary CI.
Earlier analysis revisions and historical captures remain unchanged.

## Observed Security completion delta

The original in-progress capture remains immutable. The later actual run
resource and the completed Security job are retained separately in
`run-47039876946-completed.json` (source run and exact attempt-2 job
listing). All 16 other attempt-2 job rows matched the original capture
exactly; the run-level changes were status, conclusion and updated_at only.
The new job finished SUCCESS at 2026-12-03T09:26:45Z, 1,508 seconds after
its original start. Overlaying only those two records in a disposable
replay produces 11,908 completed seconds for the same selected Main scope,
including 2,721 actual rerun seconds; the excluded inherited intervals
remain 7,022 seconds and the incomplete-job count becomes zero.
The original three-file historical sample is unchanged. The completed
overlay uses cutoff 2026-12-03T09:26:47Z. No repository-wide capture or
matched performance savings are claimed.
