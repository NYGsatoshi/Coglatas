# MQ-07: prepare a single-field queue trial and reversal

Refs #2452 and #2445. **Preparation only.** No live change or policy adoption
is authorized by this document. Current observed settings are 6 build entries,
max 3 merge entries, minimum 1, wait 1 minute, timeout 180 minutes,
ALLGREEN/SQUASH; checked-in bootstrap remains 2/1. Retain the live policy until
a matched measurement establishes a reason to change one field.

## Preconditions

Use a landed, independently reviewed planner from Main. A repository
administrator serializes all ruleset administration (including UI and other
jobs), obtains complete administrator visibility, and records a measured
baseline and reviewed decision with one numerical field, expected old/new
values, explicit UTC baseline/trial windows, metric, criterion and rollback
role. Strings in the decision document are references, not proof of approval;
the administrator verifies them outside the planner. No token is passed into
the planner. It performs no network requests. Ordinary PR/group CI has no
administration authority.

## Capture and plan

From a trusted administrator checkout use an authenticated `gh` CLI session.
Capture all pages; stop if any request or command fails. The following is a
read-only Bash function (requires jq):

```sh
set -euo pipefail
umask 077
capture() {
  local d="$1" repo="Coglatate/Coglatas"
  mkdir "$d"
  gh api "repos/$repo" > "$d/repository.json"
  gh api "repos/$repo/branches/main" > "$d/branch.json"
  gh api "repos/$repo/rulesets/28357269" > "$d/queue.json"
  gh api "repos/$repo/rulesets/24643016" > "$d/protection.json"
  gh api --paginate --slurp "repos/$repo/rulesets?includes_parents=true&per_page=100" |
    jq 'add // []' > "$d/rulesets.json"
  gh api --paginate --slurp "repos/$repo/rules/branches/main?per_page=100" |
    jq 'add // []' > "$d/effective.json"
  jq -n --slurpfile repository "$d/repository.json" \
    --slurpfile branch "$d/branch.json" --slurpfile queue "$d/queue.json" \
    --slurpfile protection "$d/protection.json" --slurpfile rulesets "$d/rulesets.json" \
    --slurpfile effective "$d/effective.json" \
    '{repository:$repository[0],branch:$branch[0],queue:$queue[0],
      protection:$protection[0],rulesets:$rulesets[0],effective:$effective[0]}' > "$d/capture.json"
}
```

Save the directory privately; do not publish raw repository responses or
credentials. Create a reviewed decision JSON containing `field`, `old`, `new`,
`baseline_from`, `baseline_to`, `trial_from`, `trial_to`, `baseline_ref`,
`approval_ref`, `metric`, `criterion`, and `rollback_role`. UTC timestamps
must include Z or +00:00. The planner deliberately accepts only the already
discussed hypotheses (build 2/4/6, max merge 1/3/4/5, timeout 60/90/180);
none is selected here. Any other setting needs a reviewed extension.

```sh
capture initial
python3 -B scripts/ci/plan-main-merge-queue-trial.py plan \
  --capture initial/capture.json --decision reviewed-decision.json > plan.json
```

Inspect the entire plan; the forward and reverse payloads differ by only the
selected numerical field. The planner requires exact repository ID, both
ruleset IDs, repository ownership, active scope, complete bypass visibility,
no extra active ruleset, strict six-check producer binding and thread
resolution, and equality of the effective rule inventory. The existing
protection policy is captured, not rewritten.

## Future authorized in-place update and readback

Only after separate measured trial approval and with the administration lock
held, re-read immediately before the write. The forward preflight requires the
unchanged original queue revision and unchanged protection. Review the emitted
payload against the approved plan. The commands below describe an eventual
administrator procedure; **do not execute the PUT in the current no-change
state**.

```sh
capture immediately-before
python3 -B scripts/ci/plan-main-merge-queue-trial.py preflight \
  --capture immediately-before/capture.json --plan plan.json --direction forward > forward.json
# Only after separate authorization, under serialized administration:
gh api --method PUT repos/Coglatate/Coglatas/rulesets/28357269 --input forward.json > write-response.json
capture immediately-after
python3 -B scripts/ci/plan-main-merge-queue-trial.py check \
  --capture immediately-after/capture.json --plan plan.json
```

Expected post-write classification: `after`. Preserve original responses and
the observed after snapshot. If the PUT or readback is interrupted, do not
repeat blindly: capture fresh complete state and classify. `before` means
original values and revision; `prior_values_changed_revision` means values
match but the revision has changed (including a verified reversal); `after`
means the reviewed trial values. Any other state or incomplete capture fails.
Even an `after` result is not proof of which actor performed the write.

There is no server-side compare-and-swap asserted here: serialization,
immediate preflight, and readback are mandatory, and an intervening change
requires investigation. Do not create/delete/disable a ruleset or change
protection to recover.

## Future authorized reversal

When rollback is required, keep the same ruleset ID and re-read against the
verified post-update snapshot. A changed after-state revision stops reversal
for administrator reconciliation. Preserve every other field.

```sh
capture immediately-before-reverse
python3 -B scripts/ci/plan-main-merge-queue-trial.py preflight \
  --capture immediately-before-reverse/capture.json --plan plan.json \
  --direction reverse --reference immediately-after/capture.json > reverse.json
# Only after authorization under serialized administration:
gh api --method PUT repos/Coglatate/Coglatas/rulesets/28357269 --input reverse.json > reverse-response.json
capture reversed
python3 -B scripts/ci/plan-main-merge-queue-trial.py check --capture reversed/capture.json --plan plan.json
```

Expected reverse readback: `prior_values_changed_revision` (or `before` if the
service preserves its revision), with exact original policy and unchanged
protection. Repeat classification, not writes, after interruption. Confirm
actual effective settings and a fresh valid group before claiming recovery.

Run `python3 -B scripts/ci/test-setup-main-merge-queue.py`. Offline fixtures
exercise planning, wrong identity/visibility, effective rules, drift,
interruption and reversal. They do not prove live API PUT behavior. A real
trial, matched comparison and rollback qualification are still open.
