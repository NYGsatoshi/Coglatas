# MQ-05 observed critical path: keep the current execution layout

Observed on 2026-12-01 UTC. Read-only analysis of completed attempt 1 runs. **No worker/shard change, required-gate replacement, or causal savings claim is supported by these observations.** The native merge-group critical path ends in the existing single-worker Playwright suite. The full #2501 route ends in Security, a different workload.

## Sources and immutable scope

| Observation | Immutable workflow head | Tested frontend checkout | Primary record |
|---|---|---|---|
| Native merge group | `a786a4225c7308733f0e2495f886d9d641260e63` | Same candidate SHA | [Run 46585859720](https://github.com/Coglatate/Coglatas/actions/runs/46585859720) |
| Full PR #2501 | `e708f0a265db5db4cb3b5b3fd023c993c477e1bf` | `3f7e48ccb9cd91b31b1ba14c4850e25cb646334e`, synthetic merge into `786cd31d978c1babb672b0df3171940fde5fa02c` | [Run 46620732958](https://github.com/Coglatate/Coglatas/actions/runs/46620732958) |
| Earlier full Security | `1aab6630b2fb1de0c01f5392f54cbe37bce43f79` | Not separately extracted | [Run 46576525250](https://github.com/Coglatate/Coglatas/actions/runs/46576525250) |

Native job metadata comes from the [published MQ-03 capture](https://github.com/Coglatate/Coglatas/blob/4b754a13063b141a0915a451a0aa84b15643d1ff/docs/verification/merge-queue-post-2496/capture.json). #2501 run/job metadata and the four examined job logs were read through GitHub's read-only API. The [JSON companion](profile.json) retains IDs, timestamps, job totals, source hashes and reproduction endpoints. The [identity appendix](playwright-identities.json) retains every parsed Playwright list-reporter record. See the [package provenance](README.md) and [current implementation contract](../../ci/merge-queue-critical-path.md).

## Critical path and execution cost

| Metric | Native merge group | Full PR #2501 |
|---|---:|---:|
| Run created | 05:50:07 | 09:51:37 |
| Final required PR CI gate completed | 06:16:08, frontend-test | 10:21:58, security-scan |
| Request to final required PR CI gate | **1,561 s (26m 01s)** | **1,821 s (30m 21s)** |
| Execution along the required dependency chain | 1,552 s | 1,810 s |
| Dependency-ready/start residuals on that chain | 9 s | 11 s |
| All 17 PR CI jobs, summed execution | **2,568 s (42.80 min)** | **4,726 s (78.77 min)** |
| Workflow conclusion after final gate | 1 s | 1 s |

The native chain is request → 3 s → **route 37 s** → 3 s → **frontend producer 80 s** → 3 s → **frontend-test 1,435 s**. Native Publication Readiness and performance-fast completed at 05:50:33 and 05:50:34, before this final gate. [Native frontend job](https://github.com/Coglatate/Coglatas/actions/runs/46585859720/job/142432309239)

The #2501 chain is request → 4 s → **route 37 s** → 4 s → **.NET producer 130 s** → 3 s → **security-scan 1,643 s**. Its frontend finished at 10:12:38, **560 s before Security**; accelerating that frontend alone would not reduce this run's final required-check time. [Security job](https://github.com/Coglatate/Coglatas/actions/runs/46620732958/job/142551175665)

Residuals mean job start minus prerequisite completion, plus the initial request-to-route interval. They include scheduling/orchestration and do **not** independently measure runner-capacity waiting. Summed job execution is neither CPU time nor GitHub billed minutes. It covers this PR CI workflow, not every repository workflow or MQ-02's window-clipped phase totals.

## Native frontend bottleneck

| Component | Native | #2501 |
|---|---:|---:|
| Frontend producer total | 80 s | 175 s |
| Producer Angular install / build | 24 / 42 s | 15 / 31 s |
| Producer Storybook | Skipped | 100 s |
| frontend-test total | 1,435 s | 1,038 s |
| Before parallel step | 40 s | 37 s |
| Angular dependency install in consumer | 23 s | 14 s |
| Artifact download | 2 s | 1 s |
| **Parallel frontend step** | **1,388 s** | **997 s** |
| Angular test reporter duration | **543.24 s** | **332.03 s** |
| Playwright reporter duration, rounded | **21.9 min** | **15.6 min** |
| After parallel step | 7 s | 4 s |
| Group keyboard + Search observation uploads | 4 s | 2 s |

Both runs report Angular **176 files / 2,360 tests passed** and Playwright **474 scheduled / 461 passed / 13 skipped, using 1 worker**. All selected unit, static and Playwright lanes exit 0. The native static architecture test reporter gives 95.69 s; #2501 gives 50.96 s and additionally runs the license tests. Angular's reporter labels imports as 70% / 69% of its internal breakdown; these percentages are not a substitute for independently timed wall-clock phases. [Native log](https://github.com/Coglatate/Coglatas/actions/runs/46585859720/job/142432309239) · [#2501 frontend log](https://github.com/Coglatate/Coglatas/actions/runs/46620732958/job/142551614842)

Native Playwright's printed individual durations sum to 1,299.076 s; #2501's sum to 928.14 s. The longest native individual record is 23.8 s. These rounded values indicate broadly distributed browser work, without identifying one test whose removal or tuning would explain the whole 23-minute step. The aggregate parallel step includes Docker/launcher/setup work not independently partitioned by the available logs.

### Identity and timing limits

The appendix contains **474 unique observed project/file/line/title identities** per run, complete reporter ordinals 1–474, no duplicate identities, and the **same identity/status set** in both runs. It preserves the exact 13 skipped identities, including seven desktop and six mobile cases. No failure/retry/flaky reporter markers were observed.

This is **not canonical Playwright TestCase.id evidence**, an independent source discovery roster, runtime skip authorization, or authenticated lifecycle/producer provenance. Absence of printed retry markers is not a fail-closed retry attestation. Angular identity equivalence was not collected.

The [parallel helper](https://github.com/Coglatate/Coglatas/blob/e708f0a265db5db4cb3b5b3fd023c993c477e1bf/scripts/ci/parallel-lane-lib.sh) writes each child to a file, waits for all children, and only then prints their logs. Frontend output is replayed at approximately 06:16:01 / 10:12:34. Those outer timestamps cannot identify individual lane start/end or per-test wall-clock positions.

Both frontend logs show runner image ubuntu-24.04 **20261122.23.1**, runner **2.338.2**, host Node **26.13.1**, selected host npm **11.17.0**, container npm **11.19.0**, the same restored npm cache key, and the same Playwright **v1.64.0-noble** image digest. Physical runner resources and contention were not measured. Shared image/cache metadata does not create a controlled A/B comparison.

### Small setup candidate rejected

“Install UI runner dependencies with reviewed lifecycle policy” takes **05:52:29–05:52:30 (1 s)** natively and **09:55:43–09:55:43 (0 s at API precision)** in #2501. Removing a possibly redundant host install therefore has only a measured **1-second native ceiling** in these observations. The design audit recommends keeping it outside MQ-05 performance work; zero at second precision does not mean zero work.

## Full Security bottleneck and comparator

Native Security lasts **14 s** and skips runtime, dependency/image scans and OpenAPI contract work. It is not representative of full Security. #2501 runs the full route:

| #2501 Security component | Elapsed |
|---|---:|
| Entire job | 1,643 s |
| Before runtime parallel step | 366 s |
| Shared .NET download / restore / NuGet scan | 3 / 13 / 11 s |
| SEC-01 / AV-MIG contract | 233 s |
| ZAP harness contract | 12 s |
| Runtime image build | 82 s |
| **Three isolated runtime lanes in parallel** | **1,261 s** |
| Trivy / Gitleaks | 11 / 1 s |
| Sanitized ZAP upload | 2 s |
| All work after parallel step | 16 s |

Inside the buffered Schemathesis lane, the three sequential role scans report:

| Role | Total scanner duration | Coverage phase | Seed |
|---|---:|---:|---:|
| anonymous | 316.77 s | 233.83 s | 1256826717 |
| alpha-restricted | 473.55 s | 396.21 s | 1256827024 |
| alpha-owner | 305.37 s | 257.90 s | 1256826818 |
| **Sum** | **1,095.69 s** | **887.94 s** | |

Each runs examples, coverage and fuzzing, with max_examples 3; all scanner exits are 0. This is the largest directly measured scanner work. **The last-finishing complete lane is unknown**: container preparation/cleanup lack independent lane timing, and all outer timestamps are buffered. ZAP's explicitly timed phase sums are 264 / 264 / 261 s for owner/restricted/beta-owner, including active scans of 228 / 229 / 224 s, but these sums omit untimed role work. The three security lanes already run concurrently with isolated stacks; role splitting is not justified by the aggregate duration alone.

The [earlier full Security job](https://github.com/Coglatate/Coglatas/actions/runs/46576525250/job/142402733101) took **1,617 s**, including **1,232 s** in runtime parallel execution, **225 s** for the contract and **84 s** for image build. This supports treating #2501's duration as an observed full workload, not proof of a hang or a new regression. Different heads, inputs, seeds and unmeasured resource conditions prevent a causal comparison.

## Decision and bounded next step

**Keep the current full required gate, one Playwright worker, and existing three isolated security lanes.** The two routes are not before/after performance controls; no savings are claimed. The native target is frontend execution, while the full route's bottleneck is Security.

[Issue #1736](https://github.com/Coglatate/Coglatas/issues/1736) remains open with **REQUIRED_GATE_NO_GO**. Its prior optional two-runner experiment added **766 runner-seconds (+20.1%)** while the full required frontend still finished last, without independent test-ID union attestation. It explicitly requires source-bound runtime skip/retry evidence, producer provenance, preservation of all six required checks and existing evidence ownership, and reproducible global critical-path/cost results before promotion.

A bounded next work item is an **evidence prerequisite with no concurrency or coverage adoption**:

1. Discover canonical TestCase.id values from the exact source, independently of execution. Bind the source SHA, run and attempt; distinguish declaration-time expectations from actual runtime skips.
2. Record real reporter events for ID, status, retry, outcome and lifecycle. The observation prerequisite rejects missing/duplicate/unknown IDs and incomplete or malformed receipts, while preserving existing retry and skip semantics. Future optimization qualification must independently evaluate skips, retries, interruptions and global errors; a complete observation does not approve them for an optimization experiment.
3. Authenticate the producer job/artifact ID and archive bytes. Preserve Angular/Vitest, full Security, required topology, keyboard/Search observations and browser failure reports.
4. Add monotonic timing around existing lane setup, tests and cleanup, and record all runner-seconds and transfer bytes. Only then evaluate a separate bounded experiment against the unmodified full reference.

These observations identify where time is spent; they do not yet prove a safe latency-reduction implementation.

## Reproduction and companion files

Use GitHub GET endpoints `/repos/Coglatate/Coglatas/actions/runs/<run-id>`, `.../jobs?filter=all&per_page=100`, and `/actions/jobs/<job-id>/logs`. The log reads used `mcp__codex_apps__github_fetch_workflow_job_logs` for jobs 142432309239, 142551614842, 142551175665 and 142402733101. Inspect source with `git show <immutable-head>:<path>`.

Calculate job seconds as `completed_at - started_at`, sum all 17 jobs, and separately add the critical chain's jobs and dependency-ready/start gaps. Parse every Playwright list record by status symbol, ordinal, project and title/location, stripping ANSI and the final printed duration; require 474 unique records and ordinals 1–474 before comparing sets.

- [profile.json](profile.json): structured facts, all job intervals, source hashes, scanner details and limitations.
- [playwright-identities.json](playwright-identities.json): complete observed reporter identities/statuses/durations for both runs, explicitly marked as non-qualifying evidence.
