# Owner-controlled default-branch rulesets

These JSON files are the import payloads for the simplified single-maintainer protection model.

## Security model

- `NYGsatoshi` (GitHub user id `285141121`) is the only intended default-branch update authority.
- The owner is configured with `bypass_mode: always` so normal development cannot be deadlocked by repository-owned Governance CI.
- Non-owner actors do not receive a ruleset bypass.
- `Owner Merge Authority` uses the branch `update` restriction so a future collaborator does not automatically gain authority to update `main`.
- Ordinary CI remains available and is required for non-bypassing actors: `build-test`, `frontend-test`, `security-scan`, and `publication-readiness`.
- Commit signatures are not merge-required. PR commit history is preserved as pushed; ordinary CI and repository permissions remain the merge protection boundary.

## Import order

1. Import/update `01-public-main-owner-controlled.json`.
2. Import/update `02-prreview-owner-bypass.json`.
3. Import/update and activate `03-owner-merge-authority.json`.
4. Confirm the only bypass actor in all three rulesets is `User:285141121` with mode `always`.
5. Confirm the strict ruleset requires only `build-test`, `frontend-test`, `security-scan`, and `publication-readiness`, and does not require `External PR approval policy`, `GOV-RULESET-001`, or signed commits.

The legacy ruleset names are intentionally retained where practical to avoid unnecessary identity migration. These files describe GitHub repository administration state; they are not consumed as a blocking live-drift Governance CI contract.

## Native merge queue for main

`main-merge-queue.json` is a separate repository ruleset. The setup creates
only this exact-branch rule and reads back its effective settings. The existing
main checks, review rules, bypass lists and up-to-date requirement are managed
separately. The new queue rule has no bypass actors. It uses squash, builds up
to two candidates concurrently, merges one PR at a time, requires every
candidate to be green, and allows 180 minutes for check results.

A GitHub merge group tests the proposed combination against current main.
The four checks in PR CI and the Publication Readiness and API Performance
workflows run on `merge_group.checks_requested` as well as on pull requests.
Selective checks classify the complete group and use the existing applicability
and failure policies. GitHub applies the queue to PRs targeting main, including
manual merges. Native auto-merge opt-in is a separate policy.

### Activate on merge

Before merging the setup PR, create the **merge-queue-administration** Actions
environment in repository Settings. Select **Selected branches and tags** and
allow only the **branch** `main`. Add the **environment secret**
`MERGE_QUEUE_ADMIN_TOKEN` with a short-lived fine-grained credential scoped to
this repository and repository **Administration: write** and **Contents: read**.
Keep the credential at environment scope. If environment approval is configured,
the post-merge job will wait for that approval. Regular PR and merge-group
workflows run without this credential.

When the setup lands on main, **Configure main merge queue** runs automatically.
The script compares the live required checks and their producing apps with
`governance/required-checks.json`, checks the landed files, and creates the
reviewed ruleset if absent. An identical active ruleset is a successful no-op.
A different queue or a changed existing ruleset stops setup for review.
Re-run the workflow on main after correcting configuration or credential
issues. The built-in Actions token cannot administer repository rulesets.
After a successful install, expire or remove the bootstrap credential.

### Apply from an administrator's checkout

An administrator can also activate the same policy without storing a credential
in Actions. After merging, update the checkout to main, run the read-only plan,
then run the installer with an authenticated GitHub CLI session with the
repository permissions above. Run from the repository root.

```sh
python3 scripts/ci/setup-main-merge-queue.py
GH_TOKEN="$(gh auth token --hostname github.com)" python3 scripts/ci/setup-main-merge-queue.py --apply
```

Verify the ruleset under **Settings → Rules → Rulesets**. To confirm end-to-end
operation, enqueue a reviewed PR intended for merge and inspect the six required
check results on the generated merge-group SHA. Once they pass, GitHub can merge
that PR automatically. To suspend the queue, disable only **Coglatas main merge
queue** in Settings. Leaving it disabled also prevents the installer from
silently reactivating it.


### MQ-07: measured single-field trial (planning only)

The observed live settings may differ from the bootstrap file. Do not use
`--apply` to reconcile drift; the bootstrap's refusal remains unchanged.
See [the offline trial planner runbook](../../docs/ci/merge-queue-trial-plan.md).
The planner does not contact GitHub or modify a ruleset. Current live
configuration is retained pending an independently reviewed measured decision.
