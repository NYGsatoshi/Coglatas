# Required-workflow candidate concurrency

This is the focused concurrency correction for
[MQ-03](https://github.com/Coglatate/Coglatas/issues/2448), under
[#2445](https://github.com/Coglatate/Coglatas/issues/2445). The inventory was read
from Main `a786a4225c7308733f0e2495f886d9d641260e63` on 2026-12-01.

## Observed collision and scope

GitHub reused
`gh-readonly-queue/main/pr-2330-a4f06fa1e33f9ce155af61d93025bdbed57c39fa`
for two distinct candidates in the fixed MQ-02 capture:

| Candidate SHA | First requested UTC | PR CI run | Publication run | API Performance run |
| --- | --- | --- | --- | --- |
| `ce3ca60329821fd839231e371ec3f092557f7128` | 2026-12-01 04:18:03 | [46574735463](https://github.com/Coglatate/Coglatas/actions/runs/46574735463) | [46574735475](https://github.com/Coglatate/Coglatas/actions/runs/46574735475) | [46574735399](https://github.com/Coglatate/Coglatas/actions/runs/46574735399) |
| `26a81cb0222506ea27e7889a5c7390adbfa75b53` | 2026-12-01 04:24:55 | [46575558624](https://github.com/Coglatate/Coglatas/actions/runs/46575558624) | [46575558654](https://github.com/Coglatate/Coglatas/actions/runs/46575558654) | [46575558561](https://github.com/Coglatate/Coglatas/actions/runs/46575558561) |

[PR #2496](https://github.com/Coglatate/Coglatas/pull/2496) corrected PR CI's key
after the first caller was cancelled and its required Functional work failed.
Publication Readiness and API Performance still used the queue ref as their
fallback identity at the inspected Main revision. Their runs in this particular
pair succeeded; the capture does not establish cancellation or recovered minutes
for those two workflows.

The remaining expressions nevertheless assign the same concurrency group to
distinct candidates when that ref is reused. Publication Readiness can cancel
an active candidate because its cancellation predicate is true. API Performance
retains an active group run, but a third candidate can replace an already-pending
one in the shared group.

GitHub's [concurrency documentation](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency)
defines one active execution per group and, by default, one pending execution.
A new arrival replaces an existing pending execution independently of
`cancel-in-progress`; that predicate controls cancellation of the active one.
The optional `queue` property is not configured in these workflows.

This correction inserts `github.event.merge_group.head_sha` before the existing
ref fallback in the two remaining required workflows. The three workflows now
identify ordinary PR work by PR number and group work by candidate SHA. Their
workflow-specific prefixes keep their concurrency domains separate.

## Active inventory

| Workflow | Entry points | Group suffix after this correction | Cancellation of active work |
| --- | --- | --- | --- |
| `.github/workflows/ci.yml` | Unfiltered PR; `merge_group: checks_requested` | PR number, else group SHA, else ref | Always enabled; #2496 already supplied its candidate identity |
| `.github/workflows/publication-readiness.yml` | Unfiltered PR; group request; main push; manual dispatch | PR number, else group SHA, else ref | Always enabled |
| `.github/workflows/performance-api.yml` | Unfiltered PR; group request; main push; manual dispatch | PR number, else group SHA, else ref | Enabled only for `pull_request` |

The required contexts are traced through
[`governance/required-checks.json`](../../governance/required-checks.json): PR CI
emits `build-test`, `frontend-test`, `security-scan` and `functional-fast`;
Publication Readiness emits `publication-readiness`; API Performance emits
`performance-fast`.

PR CI calls `functional-validation.yml` and `resharper_pr.yml`. These reusable
workflows accept `workflow_call` and contain no additional workflow/job
concurrency groups. Their jobs therefore remain under the caller's concurrency
boundary. Main CI also calls `functional-validation.yml`, and calls
`main-validation.yml` for its Main Test/Frontend/Security jobs. Main Validation
likewise declares no competing concurrency group.

GitHub's [reusable-workflow reference](https://docs.github.com/en/actions/reference/workflows-and-actions/reusing-workflow-configurations)
explains that a called workflow uses its caller's workflow context. A new shared
group added to caller and callee can therefore cause the caller to be cancelled.
The regression suite checks the actual local call targets and the absence of
such nested groups.

### Main and manual behavior recorded for follow-up

Publication and API Performance main-push/manual runs still fall back to
`refs/heads/main`. They can share a pending slot, and Publication can cancel
active work on that ref. Repeated Main pushes share those identities too.
The new group-SHA term is absent on those events, so this patch retains those
existing outcomes explicitly.

Main CI (`main-build-artifacts.yml`) has no top-level concurrency group. Its
`main-dotnet-build`, `main-frontend-build`, `main-build-artifacts` and
`qodana-cloud` jobs use separate prefixes with `github.ref` and active
cancellation enabled. Its artifact consumers and final required projections
depend on same-run producers. These Main consumer obligations need the MQ-08
inventory before selecting a broader change to producer supersession. No claim
that every required Main execution is independently preserved follows from this
candidate-only correction.

## Regression contract

Run from the repository root with Python and the repository's Ruby/Psych parser:

```sh
python3 -B scripts/ci/test-merge-queue-concurrency.py
python3 -B scripts/ci/check-required-pr-checks.py
python3 -B scripts/ci/test-required-pr-checks.py
python3 -B scripts/ci/test-publication-readiness.py
ruby scripts/ci/check-workflow-trust-boundaries-upper-bound.rb
```

The new suite parses the actual workflow YAML using
`workflow-trust-boundaries-lib.rb`. Its small evaluator supports only the current
property fallback and event-name string comparisons; unknown properties, expressions
and pending-queue policies fail the test. It does not evaluate arbitrary code
or attempt to reproduce GitHub's entire expression engine.

| Fixture | Expected outcome |
| --- | --- |
| Two heads of one ordinary PR | Same group; superseded active/pending work can be replaced |
| Two different PRs | Distinct groups |
| Two distinct group SHAs sharing a queue ref | Distinct groups; neither cancels the other |
| Three distinct SHAs sharing that ref | Each has its own pending slot; an older candidate is not replaced by another candidate |
| Same-SHA additional attempt | Same identity and the workflow's existing cancellation predicate |
| PR, group, main and manual entry points | Group candidates stay separate; existing main/manual collisions are recorded explicitly |
| Three required workflow families on one candidate | Distinct workflow-specific groups |
| Local reusable dependencies | Actual call edges remain present without a competing nested concurrency key |
| Old ref-only expressions restored in a test mutation | Reproduces active cancellation for Publication and pending replacement for both workflows |

Before the two workflow edits, the new suite produced four failing subcases:
candidate isolation and pending-candidate preservation in each affected workflow.
After the edits, all 12 tests pass. Publication Readiness invokes the new suite.
These fixtures establish the evaluated identity and cancellation contract. Hosted
overlap and successful six-context completion on live candidates remain separate
observations.

## Comparison and rollback

The one-hour MQ-02 baseline precedes #2496. The
[post-#2496 observation package](../verification/merge-queue-post-2496/README.md)
now records `[2026-12-01T05:46:37Z, 2026-12-01T06:46:37Z)`, with the same scan
start. It contains the sanitized capture, deterministic reports and independent
arithmetic/check evidence, collected with 85 read-only GETs and the pinned MQ-02
collector. Source retrieval times are distinct from capture normalization time.

That hour is after #2496 but **before this MQ-03 patch**. One candidate completed
all six contexts and landed as #2336. The #2496 landing at the inclusive boundary
is explicitly unattributed because its candidate predates the scan. The 628.85
observed execution minutes include 495.7 Main-push minutes, 88.7 PR minutes and
44.45 group minutes. There is no overlapping candidate pair in this sample.

The package records unavailable route/cache evidence and unmatched event/runner
mix. Its single attributable landing cannot establish savings, throughput
capacity or a reduction in the slowest required path. The earlier 42.816667
cancelled execution minutes cover the selected baseline cohort; subtracting this
hour's 23.066667 cancelled minutes would not estimate savings. A hosted
comparison after the MQ-03 patch remains separate from this intervening-state
observation and from the static regression contract.

For rollback, revert this correction's squash commit in a focused PR, including
the two group-expression changes, its regression suite and its Publication
invocation. Run the existing required-check topology/contract, publication and
trust-boundary checks. Review the two restored expressions explicitly:

```yaml
# Publication Readiness
group: publication-readiness-${{ github.event.pull_request.number || github.ref }}
# API Performance
group: performance-api-${{ github.event.pull_request.number || github.ref }}
```

A rollback restores the known ref-collision behavior and requires retained run
evidence explaining the decision. Live queue rules, check identities and
permissions are outside this patch. The hosted comparison after the MQ-03 patch
and the Main consumer follow-up remain open until their evidence is recorded.

## OSV follow-up — 2026-12-05

The fixed MQ-03 cohort contains a cancellation of an independently requested OSV
candidate: [run 47136759321](https://github.com/Coglatate/Coglatas/actions/runs/47136759321)
(candidate `88c2257223093f5083272e3468e2d847abcdef1e`) started at
15:17:34 UTC and was cancelled at 15:18:09 UTC on 2026-12-03. A distinct candidate
`6e0873a1ed52f04f73e495774fd52406d53a0b4f`, [run 47136873626](https://github.com/Coglatate/Coglatas/actions/runs/47136873626),
was created at 15:18:03 UTC on the same queue ref and succeeded. The old OSV
expression assigns these two candidates the same concurrency group and enables
active cancellation. The specific GitHub cancellation initiator is not exposed;
this is a reproduced key collision and an overlapping cancellation observation,
not proof of who initiated it or of recovered minutes.

The follow-up inserts the existing merge-group SHA fallback into OSV's
workflow-specific group. OSV is **not** added to the six required contexts.
Ordinary PR, same-SHA attempts, main-push, schedule and dispatch identities and
cancellation policy are retained. Scanner commands, budgets, reports, job names,
permissions and admission are unchanged. The existing Publication Readiness
suite now exercises the additional candidate workflow, including the observed
pair and old-expression mutation, without changing the registry assertion.

Native overlapping-candidate confirmation and independent review remain open.
Revert only this follow-up commit if its independently reviewed rollout needs
rollback; the earlier three required-workflow corrections remain intact. Do not
use the observed 35-second cancelled interval as a performance-saving estimate.
