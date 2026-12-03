# Observation after PR #2496

This package records one hour after
[PR #2496](https://github.com/Coglatate/Coglatas/pull/2496) corrected PR CI's merge
group identity. **The reporting window predates deployment of the MQ-03 changes
proposed here to Publication Readiness and API Performance**. It is evidence
about that intervening state, not a measurement of the effect of the MQ-03 patch.

## Window and provenance

| Field | Value |
| --- | --- |
| Repository / base branch | `Coglatate/Coglatas` / `main` |
| Reporting window, UTC | `[2026-12-01T05:46:37Z, 2026-12-01T06:46:37Z)` |
| Original run creation scan starts | `2026-12-01T05:46:37Z` |
| Window boundary | #2496 merged at `2026-12-01T05:46:37Z` as `661fdd8d47291ccbd3913d77fc36b0fd0f0be0ff` |
| Source GET observations, UTC | `2026-12-01T07:56:29.286060Z` through `2026-12-01T08:03:41.055Z` |
| Effective branch rules retrieved, UTC | `2026-12-01T07:56:29.286060Z` |
| Capture normalization timestamp, UTC | `2026-12-01T08:08:46.507853Z` |
| Pinned MQ-02 collector commit | [`bc8a51b1ba3c06facd184f77ae3e3280d0f6a495`](https://github.com/Coglatate/Coglatas/commit/bc8a51b1ba3c06facd184f77ae3e3280d0f6a495) |
| Collector and analysis source hash | `sha256:68b2a7e4c6253a42d45922a97d98dbacd958ba7e11ea018fe78774c6c67ebc31` |

The source hash is the collector's `revision()` digest: SHA-256 over each filename
followed by its exact bytes, in order, for `collect-merge-queue-metrics.py`,
`merge_queue_metrics.py` and `required_check_contract.py` under `scripts/ci/`.
The commit pins their surrounding checkout; both the capture and report retain
the digest. The normalization timestamp is distinct from source retrieval times.

Collection used **85 read-only GETs**: 84 authenticated GitHub connector reads
and one public GitHub REST read of the effective branch rules. No live queue or
required-check setting was changed.

| Requested API material | GETs |
| --- | ---: |
| Workflow-run listing | 1 |
| Attempt-specific job pages | 70 |
| Check-run pages | 2 |
| Commit-associated PR pages | 2 |
| Workflow source files at their requested SHA/path | 3 |
| PR timelines | 5 |
| PR listing | 1 |
| Effective branch rules | 1 |
| **Total** | **85** |

The task adapter replayed cached responses through the pinned collector. For the
three Contents requests, the connector returned exact source text; the adapter
wrapped that text in a base64 Contents envelope for the collector parser. The
public rules response contained five rules on its first page at `per_page=100`,
completing that requested listing. Policy observation time was taken from that
response's retrieval metadata, not the later normalization time. The sanitized
capture retains transport notes and observation bounds; raw connector responses
and authentication material are not part of this package.

## Artifacts and checks

| Artifact | Purpose |
| --- | --- |
| [capture.json](capture.json) | Sanitized source facts, registry, workflow job dependencies and collection metadata |
| [report.json](report.json) | Deterministic analysis, candidate/episode joins and runner accounting |
| [report.md](report.md) | Generated human-readable report |
| [independent-qa.json](independent-qa.json) | Independent runner arithmetic and six-context proof; source and packaged artifact hashes; packaging/replay verification |

The capture is ordinary JSON, with each top-level array record on its own line
for review. Reformatting preserved the parsed JSON value exactly. The QA file
retains the original corrected capture hash and records the packaged capture's
new byte hash. The two report files are unchanged from the corrected source
artifacts. Two offline runs from the pinned collector checkout each exited 0 and
reproduced both report files byte for byte.

## Observed outcome

There was one candidate SHA, `a786a4225c7308733f0e2495f886d9d641260e63`, and one
attributable landing: [PR #2336](https://github.com/Coglatate/Coglatas/pull/2336).
All six registered contexts succeeded. The first workflow-creation proxy was
`05:50:07Z`; the last required success (`frontend-test`) became available at
`06:16:08Z`; the PR landed at `06:16:16Z`. Queue wait was 19 seconds, time to
green was 1,561 seconds and time from enqueue to landing was 1,588 seconds.
The report and QA record the exact run/job IDs supporting these observations.

PR #2496 itself landed exactly at the inclusive window boundary. Its candidate
was created before the scan starts, so the capture cannot join that landing to
a candidate. It is explicitly `merged_unattributed`, excluded from attributable
throughput and queue-wait/time-to-land samples. The report therefore records one
attributable landing per observed hour, not two.

| Runner phase | Counted jobs | Completed execution minutes in the window |
| --- | ---: | ---: |
| Merge group | 22 | 44.45 |
| Pull request | 72 | 88.7 |
| Main push | 123 | 495.7 |
| **Total** | **217** | **628.85** |

The capture contains 70 runs and 248 jobs. The accounting excludes 27 skipped
jobs and four completed jobs outside the window; four counted jobs are clipped
at a boundary. Cancelled-job execution is 23.066667 minutes, all in the Main
push phase. The total is dominated by Main work and includes several workflow
families; dividing it by the single attributable landing does not isolate that
candidate's cost. These are summed observed execution intervals, not billed
minutes or measured savings.

## Interpretation limits

- API collection is complete for the explicitly requested scope. The narrow
  original-run-creation scan can omit earlier-created runs and their later
  reruns, even when some execution falls inside the hour. No earlier candidate
  groups were retained for joins. This package is not a complete accounting of
  every execution overlapping the window.
- The one green candidate supplies no overlapping, distinct candidates sharing
  a ref. It cannot demonstrate hosted collision isolation or the outcome of the
  subsequent MQ-03 changes. That contract is separately exercised by the
  [actual-workflow regression suite](../../../scripts/ci/test-merge-queue-concurrency.py).
- Route mix and cache state are unavailable, and the observed event/runner mix
  is not matched to the earlier baseline. The single-sample p50 and p95 are the
  same observation, not stable distribution estimates. Queue depth and
  backlogged throughput are unavailable, so the one landing per hour is not a
  throughput-capacity measurement.
- Sampled rules describe their later retrieval time. They do not prove the
  historical effective configuration throughout the measurement window.
  Workflow creation is a checks-request proxy, and step/prerequisite timing
  includes scheduler and dependency delay.
- The earlier baseline's 42.816667 cancelled execution minutes and this hour's
  23.066667 cancelled execution minutes describe different cohorts. Their
  difference is not a savings estimate. No cost, throughput or required-path
  improvement is attributed to either concurrency patch by this package.

An observation after the MQ-03 patch, with sufficient candidate overlap and
matched workload/runner/cache evidence, remains a separate follow-up. Existing
Main/manual ref-sharing behavior and its consumer obligations are documented in
the [concurrency inventory](../../ci/merge-queue-concurrency.md).

## Reproduce the reports offline

This MQ-03 branch does not yet contain the MQ-02 collector source. Use a
**separate checkout of the pinned collector commit**, leaving this branch's
workflow changes intact. From this repository checkout, with that commit already
available locally:

```sh
mq03_repo=$(git rev-parse --show-toplevel)
mq03_replay=$(mktemp -d)
git worktree add --detach "$mq03_replay/collector" \
  bc8a51b1ba3c06facd184f77ae3e3280d0f6a495
python3 -B "$mq03_replay/collector/scripts/ci/collect-merge-queue-metrics.py" \
  --replay "$mq03_repo/docs/verification/merge-queue-post-2496/capture.json" \
  --json-out "$mq03_replay/report.json" \
  --markdown-out "$mq03_replay/report.md"
cmp "$mq03_replay/report.json" \
  "$mq03_repo/docs/verification/merge-queue-post-2496/report.json"
cmp "$mq03_replay/report.md" \
  "$mq03_repo/docs/verification/merge-queue-post-2496/report.md"
git worktree remove "$mq03_replay/collector"
```

If the commit is absent, fetch that exact commit from `origin` before creating
the worktree. Replay itself uses only the packaged capture and Python's standard
library; it performs no GitHub requests, needs no token and does not require
Ruby. Both `cmp` commands should exit 0. Re-running a live collection later is
not a reproduction of the historical API observations in this capture.
