# Merge queue metrics

The on-demand collector implements [MQ-02](https://github.com/Coglatate/Coglatas/issues/2447)
under [the merge queue program](https://github.com/Coglatate/Coglatas/issues/2445).
It produces a sanitized capture, a machine-readable report and a Markdown report
for one repository, target branch and explicit UTC interval. The first fixed
[baseline package](../verification/merge-queue-baseline/README.md) is provisional.

## Run the collector

Use Python 3.10 or later and Ruby with its standard JSON/YAML libraries. Ruby is
used only during live collection by the existing workflow parser in
`required_check_contract.py`; offline replay and fixture tests use Python alone.
Run commands from the repository root.

```sh
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --repository Coglatate/Coglatas \
  --branch main \
  --from 2026-12-01T04:00:00Z \
  --to 2026-12-01T05:00:00Z \
  --scan-from 2026-12-01T04:00:00Z \
  --snapshot-out /tmp/queue-capture.json \
  --json-out /tmp/queue-report.json \
  --markdown-out /tmp/queue-report.md
```

`--from` is inclusive and `--to` is exclusive. Both must explicitly specify UTC
(`Z` or `+00:00`), and the reporting window must have ended. `--scan-from` sets
the earliest original workflow creation time to fetch. Its default is 24 hours
before `--from`; the example deliberately uses a narrower, bounded cohort.
Choose an earlier scan start when jobs or queue episodes may cross the boundary.

Authentication is read from `GH_TOKEN`, then `GITHUB_TOKEN`. Supply credentials
through the environment using the existing local credential mechanism. The
collector issues GET requests only. Access must cover Actions runs/jobs, commit
checks, workflow contents, pull requests, issue timelines and effective branch
rules. Public resources can be queried without a token, subject to GitHub's
unauthenticated limits. Credentials and API error response bodies are excluded
from captures and reports.

The collector reuses the repository's trusted-origin GitHub client and registry
parser. Workflow source is read at each candidate SHA. The existing PR evaluator
continues to evaluate PR events; group provenance is evaluated in the metrics
module.

### Replay and verify

```sh
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --replay scripts/ci/fixtures/merge-queue/landed.json \
  --json-out /tmp/queue-first.json \
  --markdown-out /tmp/queue-first.md
python3 -B scripts/ci/collect-merge-queue-metrics.py \
  --replay scripts/ci/fixtures/merge-queue/landed.json \
  --json-out /tmp/queue-second.json \
  --markdown-out /tmp/queue-second.md
cmp /tmp/queue-first.json /tmp/queue-second.json
cmp /tmp/queue-first.md /tmp/queue-second.md
python3 -B scripts/ci/test-merge-queue-metrics.py
```

Replace `landed.json` with `empty.json` to demonstrate a complete empty window.
The landed fixture contains six ten-second jobs, one attributable landing,
10 seconds of queue wait, 60 seconds to first green and 80 seconds to landing.
It therefore has one execution minute and one landed PR per observed hour.

Replay uses the capture's repository, branch, registry and window, with no network
access. Equal captured input and equal analysis revision produce byte-identical
JSON and Markdown. `collector_revision` identifies the collector sources when
capture began; `analysis_revision` identifies the sources used for replay. Both
hash the CLI, analysis module and existing contract helper. The captured registry
and workflow mappings are themselves part of the replay input.

| Exit code | Meaning |
| --- | --- |
| `0` | Requested collection and retained evidence have no detected completeness errors. See the cohort limitations below. |
| `2` | Reports were written with incomplete coverage or conflicting evidence. Inspect diagnostics before using totals. |
| `1` | Invalid input, unsupported capture or a fatal processing/output error. |

The snapshot is saved before analysis when `--snapshot-out` is provided. Each
output file is replaced through a temporary file. Input and output paths must be
distinct. The fixture suite is also invoked by the existing Publication Readiness
workflow.

## Captured inputs

Schema version 1 keeps only fields needed for attribution, accounting and links
to public evidence. PR titles/bodies, user email addresses, logs, runner names and
credentials are omitted.

| Field | Evidence retained |
| --- | --- |
| `window`, `coverage` | Reporting interval, original-run scan start, collection failures, excluded events and boundary limitations. |
| `registry` | Exact required contexts, workflow/job mapping and producer contract from `governance/required-checks.json`. |
| `runs` | Run ID and attempt, candidate SHA, event, target ref, workflow path, check-suite ID, timestamps and minimal PR references. |
| `jobs` | Actual job IDs, attempt, SHA, status, start/end, runner labels, step timing and evidence URLs. |
| `check_runs` | Check ID/context, candidate SHA, app ID/slug, check-suite identity, status and timing. |
| `pull_requests`, `timeline` | PR number, target/head/merge identities, enqueue/removal/merge events and removal actor. |
| `commit_pulls` | PR associations returned for inspected commits. |
| `workflow_jobs` | Job display names and direct `needs` edges parsed at the group SHA. |
| `queue_policy` | Effective merge queue settings and the time they were sampled. |

Runs and their attempts, job/check pages and PR timeline pages are traversed with
explicit pagination. Repeated page records are deduplicated. Conflicts, malformed
pagination totals and incomplete pages are reported. A 403 or 429 stops further
requests and preserves partial results. GitHub's filtered workflow-run search
[has a 1,000-result cap](https://docs.github.com/en/rest/actions/workflow-runs#list-workflow-runs-for-a-repository);
the collector splits saturated creation intervals and reports an error if even
a one-second interval cannot be resolved. Jobs are collected through the
[specific-attempt endpoint](https://docs.github.com/en/rest/actions/workflow-jobs#list-jobs-for-a-workflow-run-attempt).

## Attribution and formulas

### Required checks and candidate groups

A group is identified by candidate SHA on the selected branch's exact
`gh-readonly-queue/<branch>/pr-...` ref. Qualification requires every registered
context to match the group event, candidate SHA, captured workflow/job mapping,
Actions app ID and slug, check-suite identity, and actual job/check ID. Missing
or conflicting provenance leaves that check unknown.

Failed-job-only reruns replace the affected jobs while earlier valid executions
of unaffected jobs remain traceable. Every actual job still contributes to
execution accounting once. A latest rerun without captured jobs has unknown
scope, even when the run is completed: its earlier jobs cannot establish the
latest verdict, and observation coverage is incomplete. The report preserves the first instant when all
required checks were successful, separately from their effective state at the
window end. A later failed retry can therefore produce a failed group that had
previously been green. A result completing at or after `to` cannot certify the
group inside the window.

| Measure | Definition |
| --- | --- |
| Group time to green | First simultaneous valid success of all registered checks minus first workflow creation for that candidate. First creation is explicitly a checks-request proxy. |
| Queue wait | First associated group request minus enqueue time for that queue episode. |
| Time to land | Attributable merge time minus enqueue time for that episode. |
| Throughput | Distinct attributable queue-landed PRs inside the window divided by the full window duration in hours. |
| Rebuilds | Distinct candidate SHAs and additional workflow attempts are reported separately. |
| p50 / p95 | Nearest-rank percentile: sorted observation at index `ceil(p * n)`, using one-based indexing. Each distribution includes observed and excluded counts. |

Group durations use candidates first requested inside the window. Earlier groups
can be retained for episode joins. Episode duration populations include episodes
whose enqueue or landing falls inside the window; unknown or unfinished durations
are excluded and counted. Earlier enqueues still queued remain visible outside
that population. Earlier enqueues removed during the window are omitted from
the episode report and its removal count.
No-landings ratios and empty percentiles are `null` in JSON and `Unavailable` in
Markdown. Backlogged throughput is unavailable because queue depth is not captured.

### Queue episodes

An enqueue starts an episode; removal and re-entry remain distinct. A queue-bot
removal immediately before a merge is reconciled using its actor and timestamp.
A candidate is associated only when both commit-to-PR evidence and the queue
episode interval match. Each original workflow run retains its request time,
allowing a later request for the same candidate SHA to join a later episode.
Attempts of that run do not create another request. Candidate SHA and job counts
remain deduplicated, while the selected requests remain visible in each episode.
The branch name alone does not establish membership. Overlapping enqueue events
without a removal mark both boundaries ambiguous, exclude their latency samples
and make observation coverage incomplete.

Landing attribution additionally requires an exact match between candidate and
landed commit, an observed enqueue and a coherent merge timeline. A different
squash SHA remains `merged_unattributed`, with both identities preserved.
Unassociated groups and open/right-censored episodes remain visible. The PR head
comes from the PR API snapshot; it is not assumed to be the head at enqueue time.

The [commit-to-PR endpoint](https://docs.github.com/en/rest/commits/commits#list-pull-requests-associated-with-a-commit)
does not promise complete multi-PR merge-group membership. Attribution is
conservative and can undercount landings and queue associations when that evidence
is unavailable.

### Execution minutes and bottlenecks

For each distinct observed completed execution, seconds are
`max(0, min(completed_at, to) - max(started_at, from))`. Known execution minutes
sum those intervals and divide by 60. Cancelled execution and actual rerun
execution are included and also reported as subsets.

GitHub's partial-retry job endpoint can relist earlier completed jobs with new
job/check IDs and the later attempt number, but their original timestamps and
step results. For execution accounting only, a later-attempt job that began
before the explicit attempt start is an inherited alias only when it finished
strictly before that start and exactly one earlier actual execution in the
same run/candidate has the same captured name, status/conclusion, start/end,
runner labels and all captured step records. Both signatures must include a
nonempty job name and conclusion, a valid candidate SHA, nonempty runner
labels, and a nonempty completed step inventory with unique positive step
numbers, names, conclusions and valid ordered timestamps. Matching missing
fields or empty inventories are not positive identity evidence. Treat them
as unresolved, even when both listings omit the same information. Never
merge rows across runs or deduplicate by duration/name alone. Retain original job/check records for
gate evaluation. The report lists alias/original ID pairs and clipped duplicate
minutes excluded. An unresolved, overlapping or ambiguous retry row (including
missing attempt start) is excluded from known execution and marks observation
coverage incomplete. These excluded minutes are not recovered or billed time.
Pinned earlier analysis revisions remain reproducible; compare corrected
reports using the same analysis revision. PR, group and target-branch push
totals are split by event and runner labels. Execution minutes describe observed
runtime; they do not apply billing rounding, platform multipliers or pricing.

Missing timestamps are reported. Affirmatively running jobs can contribute an
additional elapsed lower bound when observed through the window end. Completed
jobs with missing end times have unavailable duration. Jobs with an unverified PR
base are shown separately from the known total. The per-landed-PR ratio divides
the cohort's known execution minutes by its attributable landings; it does not
assign each PR's complete lifetime cost.

The report ranks observed step durations and identifies the latest required gate.
Its prerequisite graph follows captured `needs` edges, attaching actual job IDs,
attempts and timestamps when static display names resolve uniquely. Delay after
successful prerequisites includes orchestration and scheduling. Run-start to
job-start delay additionally includes dependency waiting. Dynamic/reusable job
names can remain unresolved. Route outputs, queue depth and cache hit/miss logs
are not collected; those fields are explicitly unavailable. Large steps are
profiling leads and require matched-route evidence before an optimization decision.

## Baseline boundaries

The run search uses original creation time. A run created before `scan_from` can
be rerun or execute inside the window and remain outside the collected cohort.
Collection completeness therefore means the requested API scope was retrieved;
it does not prove repository-wide execution coverage. Retention/deletion and
absent timeline evidence can also limit historical reconstruction.

Queue settings describe their observation time, not necessarily the settings
throughout the reporting interval. Keep activation evidence and settings changes
alongside comparisons. Capture comparable route, runner and cache conditions
before treating changes in timing or cost as an improvement.

The first baseline records available post-activation traffic with explicit bounds
and limitations. MQ-02's longer live-baseline item stays open. The parent's
10-minute required path, 30% cost reduction and 2–3 times backlogged throughput
remain hypotheses for subsequent experiments. These CI execution measurements
also confer no product/API performance assurance under #1128.
