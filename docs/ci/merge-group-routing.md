# Merge-group routing and required-gate evidence

This is the implementation and verification record for
[MQ-04](https://github.com/Coglatate/Coglatas/issues/2449), under
[#2445](https://github.com/Coglatate/Coglatas/issues/2445). The starting inventory
is Main `786cd31d978c1babb672b0df3171940fde5fa02c` on 2026-12-01.

The complete group diff was already selected correctly. This change repairs
filename handling, incomplete content-diff handling and missing route-output
admission. Its hypothesis is that every required owner remains selected for
the actual group, and that unavailable routing evidence cannot certify an
exemption. It does not claim reduced execution time or measured savings.

## Source-to-gate inventory

All three workflow families accept unfiltered `merge_group: checks_requested`
events and retain read-only permissions. Their six public context names come
from [`governance/required-checks.json`](../../governance/required-checks.json).

| Context | Change selection | Evidence and final decision |
| --- | --- | --- |
| `build-test` | PR CI's `changes` job passes the event's group `base_sha` and `head_sha` to `route-main-ci-changes.sh`. The .NET producer forwards backend, EF and test-selection flags plus test scope/filter. | The always-running gate requires a successful producer and valid boolean route outputs before executing selected tests. Build archives must match the tested revision. Applicable step failures remain job failures. |
| `frontend-test` | The same full group diff supplies build, unit, architecture, license, Storybook and browser flags. The shared classifier also emits unit scope/features; this PR workflow consumes the seven booleans. | The always-running gate requires a successful frontend producer and valid boolean outputs. Selected artifacts must match the tested revision. The existing lane steps and failure propagation remain in place. |
| `security-scan` | The same diff supplies the consumed contract, verifier, dependency, runtime and image flags. The producer also forwards a migration flag that this job does not consume. | The always-running gate requires a successful .NET producer and valid consumed boolean outputs. Selected security work and same-revision artifact checks remain required; Gitleaks retains its own complete group range. |
| `functional-fast` | Only positively identified documentation can produce `functional=false` with `validated-documentation-only`. Other paths retain the existing Functional selection and its shared build producers. | Its existing guard requires successful route, runtime and Functional jobs when applicable. Exemption requires the exact documentation reason and skipped children. Unknown flags and missing/failed/cancelled/skipped applicable children fail. |
| `publication-readiness` | There is no change-based exemption. Policy, topology, trust-boundary and fixture checks run for every group. Gitleaks scans `merge_group.base_sha..GITHUB_SHA` after an ancestry check. | Invalid provenance or a failing scanner command fails the required job. The range includes every group entry; the final PR's diff is not substituted. |
| `performance-fast` | API routing selects the group base and the checked-out candidate tree. `api_k6.py` classifies all changed source and destination paths. PR/group modes include regression when the harness is affected. | Its existing guard verifies route result, actual assurance policy, applicability and benchmark state. Under the reviewed suspended policy, numerical work remains skipped and the receipt remains `SUSPENDED / NOT_EVALUATED` under #1128. |

For ordinary PRs, PR CI continues to use `pull_request.base.sha` and
`pull_request.head.sha`. API Performance continues to compare its PR base with
the checked-out revision. Manual API dispatch keeps its existing regression
mode and policy handling. This change does not switch event inputs or use a
queue ref's final PR number as a diff boundary.

The shared classifier keeps its existing scopes and owner mappings. In
particular, governance changes enable Functional and its build producers;
they do not newly select every backend unit or security lane. Candidate
concurrency is the separate [MQ-03 change](https://github.com/Coglatate/Coglatas/pull/2500).

## Reproduced defects and corrections

| Boundary | Reproduced prior behavior | Correction |
| --- | --- | --- |
| Shared router filename list | Git's quoted representation of a newline-bearing Application source path failed to select backend tests and associated owners. | Consume `--no-renames --name-only -z` output as NUL-terminated paths. Both rename endpoints remain visible. Summaries escape unusual names. |
| Shared router content inspection | Endpoint commits and the name diff could resolve while a required blob was unavailable. Failure inside an argument's command substitution was discarded, leaving a PR07 owner unselected. | Load each required content diff through an explicitly checked pipeline, with raw uncolored output. Any failure emits all 21 validation booleans, full backend/frontend scopes and `unknown-diff-run-all`, before any partial result is emitted. |
| Directory-derived selectors, found during review of NUL support | Preserving unusual directory names also allowed newline or selector-delimiter bytes to enter test filters and `GITHUB_OUTPUT`. That intermediate patch could overwrite a prior validation flag. | Validate backend namespace components and frontend feature identifiers before building selectors. Unsupported names select the full affected test suite with an empty filter/feature list. Tests require each output key exactly once. |
| API path classification | A detected rename from `src/` into `docs/`, or a C-quoted unusual source path, could report `route=false`. Harness and diagnostic classification used the same unsafe path list. | Disable rename collapsing and parse NUL-delimited paths in the shared API diff reader. Existing relevance patterns remain the policy. |
| PR CI gate admission | A successful producer with an absent or malformed boolean route output could satisfy the producer-result check, then skip work because the value was not literal `true`. | Validate the boolean outputs consumed by each build/frontend/security gate. Only explicit `true` and `false` are accepted. Valid build-only paths remain supported. |
| API harness command boundary | A failed `harness-route` command inside `[[ ... ]]` was treated as a false predicate. Empty/all-zero PR bases could leave a successful route with only fast mode. | Assign the command result outside the predicate so `set -e` propagates failure, then accept only literal `true` or `false`. Invalid required PR/group bounds cannot produce a successful route; manual dispatch retains its intentional fallback. |

The shared classifier can safely fall back to all applicable validation when a
name/content diff is unavailable. Publication and independent API routing fail
closed when they cannot establish their required provenance. Neither case
turns unknown data into a successful exemption. The API numerical-assurance
suspension and its owner-decision requirements remain intact.

## Regression evidence

The Bash router suite uses real temporary Git repositories. It compares the
complete group range with a deliberately narrower final-entry control: an
earlier backend edit followed by documentation still selects backend work,
while that final documentation commit alone receives the documentation route.
Supplying the same endpoints as a PR or group produces identical route output.

The matrix also covers frontend/backend-only edits, cross-component renames,
deleted tests, CI/governance inputs, frontend/root npm and production/test
NuGet lockfiles, missing/zero/unresolvable endpoints, unavailable Git trees,
unusual names and unavailable blobs. Corruption cases remove only disposable
fixture objects and verify the actual Git failure and full fallback. Fixture
outputs live outside those repositories so they cannot enter later commits.
Directory-name controls also cover newline injection, backend filter separators
and frontend list separators, alongside valid underscore/hyphen identifiers.

API classifier regressions also use actual Git histories. Gate tests are
separate from classifiers: they parse the actual workflow steps and execute
their Bash bodies with explicit result/output states. They verify the real
environment bindings, unconditional gate scheduling and absence of failure
masking. API command-failure tests control only the external CLI boundary;
the classifier's production behavior is tested separately. Publication tests
use real Git ancestry and a controlled Docker command to check scan arguments
and failure propagation. They do not run Gitleaks inside those local fixtures.

These tests establish source contracts and command behavior, not a reproduction
of the entire GitHub Actions scheduler or a hosted overlapping-candidate run.
The existing required-check contract suite separately rejects unsuccessful,
missing and wrong-producer check evidence.

Local verification on the final candidate source:

| Suite | Result |
| --- | --- |
| Shared router | 63 real-Git route invocations passed |
| Actual-workflow gate/command boundaries | 22 tests passed |
| API Python contracts, including eight new CLI tests | 49 tests passed |
| Performance assurance policy | 9 tests passed |
| Required-check contract | 115 tests passed |
| Publication parser | 18 tests passed |
| Main-result guards / k6 Node contracts | 9 / 9 tests passed |
| Topology, publication policy, workflow trust boundaries and whitespace | Passed |

Before correction, immutable Main's CI guards produced 80 expected failing
missing/malformed-flag subcases; the API Bash boundary produced six expected
failures across two tests; the API path suite produced 15 expected failing
subcases. The shared-router controls independently reproduced a missing backend
owner and a swallowed content failure. Review of the intermediate NUL patch
also reproduced duplicate output records; the final identifier guards and
all-invocation output-contract assertion close that regression.

### Commands

Run from the repository root with Python, Bash, Git, Node and the repository's
Ruby/Psych workflow parser available:

```sh
bash scripts/ci/test-route-main-ci-changes.sh
python3 -B scripts/ci/test-required-check-workflow-gates.py
python3 -B -m unittest discover -s tests/ci -p 'test_performance_api*.py'
python3 -B -m unittest discover -s tests/ci -p 'test_performance_assurance.py'
node --test tests/ci/performance-api-k6.test.mjs
python3 -B scripts/performance/api_k6.py validate
python3 -B scripts/ci/test-required-pr-checks.py
python3 -B scripts/ci/check-required-pr-checks.py
python3 -B scripts/ci/test-publication-readiness.py
python3 -B scripts/ci/test-main-check-results.py
python3 -B scripts/ci/check-publication-readiness.py
ruby scripts/ci/check-workflow-trust-boundaries-upper-bound.rb
```

Publication Readiness invokes the gate contract suite. The existing routing
self-test workflow executes the Bash classifier suite; API Performance's
contract step executes the API Python tests.

## Existing hosted observation and comparison limits

The fixed [post-#2496 observation](https://github.com/Coglatate/Coglatas/blob/4b754a13063b141a0915a451a0aa84b15643d1ff/docs/verification/merge-queue-post-2496/README.md)
contains candidate `a786a4225c7308733f0e2495f886d9d641260e63`, which completed
all six contexts and landed as #2336. Representative group workflows are
[PR CI 46585859720](https://github.com/Coglatate/Coglatas/actions/runs/46585859720),
[Publication 46585859963](https://github.com/Coglatate/Coglatas/actions/runs/46585859963)
and [API Performance 46585859691](https://github.com/Coglatate/Coglatas/actions/runs/46585859691).
Its first-green duration was 1,561 seconds and group execution totaled 44.45
minutes across 22 counted jobs.

That historical candidate predates this change and the MQ-03 deployment. The
capture does not contain a complete audited route-output mix or matched cache
state. It cannot demonstrate a post-patch mixed-entry candidate, the corrected
unusual-path cases or a cost improvement. The new fixtures provide the mixed
history and negative controls; hosted group evidence remains separate.

For a later comparison, record the deployed revision, explicit UTC window,
group base/head, route flags/reasons/scopes, all six check producers and
conclusions, actual job execution, runner labels and available cache/backlog
state. Match cohorts by those inputs. Selecting validation that was incorrectly
omitted can legitimately increase execution. Keep MQ-04's live comparison open
until the necessary observations exist; no reduction percentage is inferred
from the earlier one-candidate sample.

## Rollback and retained acceptance gates

Use a focused reviewed PR to revert the eventual squash commit, including its
workflow guards, classifiers, regression tests and test invocation. Record the
affected group SHA, route outputs, check/job IDs and failure before selecting
rollback. Re-run the commands above and inspect the restored behavior: a plain
revert also restores the documented path and unknown-output defects.

If a later change creates a false exemption or omits a required gate, restore
the last verified safe routing or enable full applicable validation for that
class while repairing it. Keep required context identities, producer checks,
test failure propagation and read-only group permissions intact. Live queue
settings and numerical-assurance activation are outside this correction.

Issue #2449 remains open for post-integration six-context group execution,
matched observations and a recorded keep/revert decision.
