# Static analysis strategy

## Responsibility split

| Tool | Role | Execution |
| --- | --- | --- |
| SonarQube Cloud | Build-aware C# and multi-language quality view across C#, JavaScript, TypeScript, HTML, CSS and SCSS | CI-based SonarScanner for .NET on `main` pushes and verified same-repository PR branch pushes; official App Quality Gate |
| ESLint + angular-eslint | Maintained Angular Web / TypeScript quality checks | **Current CI enforcement remains suspended.** `Frontend Static Analysis` publishes a successful SKIPPED marker, not an ESLint PASS. |
| Stylelint | Maintained Web CSS and SCSS quality checks | **Current CI enforcement remains suspended.** The no-op `Frontend Static Analysis` marker is not a Stylelint PASS. |
| ReSharper InspectCode CLI | Fast JetBrains inspection lane for .NET pull-request feedback | Every PR; runs only when .NET/config inputs changed, scopes ordinary changes to affected projects, reports `WARNING` or higher with solution-wide analysis and duplicate Roslyn analyzer execution disabled, and fails on findings in files changed by the PR |
| Qodana Community for .NET | Deep JetBrains/ReSharper repository inspection and project-model validation | Trusted `main` pushes and manual dispatch; full repository scan with strict Critical/unresolved/project-model guards |
| CodeQL | Security-oriented semantic/data-flow analysis | Every PR targeting `main`, trusted `main` pushes and weekly schedule |

The historical convergence policy prioritized .NET/security/performance work before
Avalonia/ProjectIDE implementation and suspended repository-managed
ESLint/angular-eslint/Stylelint enforcement to manage existing lint debt.
**That suspension does not deprecate the Angular Web product.** Angular Web
is an actively maintained frontend alongside a separately gated Avalonia
Desktop target. The lint toolchain and baseline remain in the repository; their
retention does not constitute an executed quality gate. Restoring enforcement
requires a separate reviewed change with scoped debt triage and real CI evidence.

SonarQube Cloud remains an independently managed cross-stack quality view, CodeQL owns security analysis, ReSharper InspectCode supplies fast pull-request feedback for .NET, and Qodana supplies the deeper trusted-main JetBrains/ReSharper repository lane.

## Frontend lint debt baseline

`tools/frontend-inspections/baseline.json`, the ESLint/angular-eslint
configuration, and Stylelint-related inspection tooling remain retained, but
**GitHub Actions does not currently enforce them**.

`Frontend Static Analysis` intentionally does not install Node/npm dependencies
or execute ESLint, angular-eslint, or Stylelint. It emits a successful
SKIPPED/audit marker solely to preserve the existing CI status-context
contract. Neither that marker nor unrelated required-check success proves the
maintained Web client passes these lint analyzers.

The frontend debt baseline must not be increased, suppressed, or silently
renamed to manufacture a green result. Re-enabling enforcement should be
addressed through a separate, reviewed plan with an explicit owner, debt
inventory, negative/positive tests, and real CI qualification. No workflows,
required status checks, thresholds, or debt budgets change in this document.

## SonarQube Cloud mode: build-aware CI analysis with native GitHub App reporting

### Existing project and desired checks

The historical September SonarCloud project was deleted; its measurements
cannot be restored. Keep the **existing, GitHub-bound** SonarQube Cloud project
(identified by `SONAR_PROJECT_KEY`) and its official
`sonarqubecloud[bot]` integration.
The desired result remains a fresh App-owned `SonarCloud Code Analysis`
Quality Gate check, PR Conversation summary, and applicable inline issues.
A custom SARIF upload or synthetic GitHub check is not equivalent.

The repository no longer uses Automatic Analysis. The canonical, single
scanner is `.github/workflows/sonarcloud-ci.yml`: pinned SonarScanner for
.NET 12.0.0 executes `begin` / .NET 10 restore+build / `end` against
`https://sonarcloud.io` using the *same* project and its organization
key supplied by `SONAR_ORGANIZATION`. The exact source SHA is checked out
with complete Git history.
Multi-language `sonar.scanner.scanAll=true` includes maintained first-party
Web JavaScript/TypeScript/HTML/CSS/SCSS alongside build-aware C#.
The workflow explicitly imports only the existing source encoding,
source exclusions, duplication scope, and narrowly reviewed
`sonar.coverage.exclusions` from `.sonarcloud.properties`, which the
.NET scanner does **not** otherwise read automatically. Generated and
dependency output exclusions remain unchanged.

For PR #1470, the only newly added Python code is the isolated
`scripts/ci/test-sonarcloud-routing.py` unittest harness. These CI test
scripts are not production source code and should not be counted toward
*application code coverage*. The precise coverage exclusion is
`scripts/ci/test-*.py`; they **remain in static analysis**, and no
frontend, C#, or other application source is excluded. Two regression
controls fail if this pattern broadens or is not imported by the scanner.
This addresses the 0% new-code coverage signal originating from
test-only source, **not** a waiver for missing application test coverage.

SonarQube Cloud's OSS plan does not support custom Quality Gates, so the
built-in 80% New Code Coverage condition cannot simply be removed or
lowered in a custom gate. Production code added in future commits must
still provide appropriate test evidence.

### Workflow trust and coverage boundaries

The publication policy forbids accessing repository secrets in a
`pull_request` workflow or running untrusted fork code with privileged
credentials. Do not use `pull_request_target`, `workflow_run` plus
unchecked PR checkout, or a custom token-bearing SARIF bridge.

The new Sonar workflow declares `contents: read` and
`pull-requests: read` on the read-only router job only, and
`contents: read` on the credentialed SonarCloud job. Workflow-wide
permission grants are not used; this resolves the SonarCloud finding
about globally declared GitHub Actions permissions.

The Sonar workflow uses only **`push` events in this repository**.
It pins the immutable GitHub repository ID and the current owning organization
ID before routing. The read-only routing job then distinguishes:

- `main`: scan the exact pushed Main SHA.
- Another branch: only pushes by the previously authorized repository owner
  account are eligible. The workflow pins its immutable actor ID after
  the move to the Coglatate organization. Query GitHub for an open PR targeting
  `main` and require the exact upstream repository ID for both head and base,
  the head branch and the pushed SHA. Only one uniquely verified PR
  is eligible; explicit Sonar PR identifiers are then supplied by the workflow.
  Renovate/other GitHub App branch pushes are intentionally skipped.
- No matching PR (including fork PRs and obsolete heads): skip analysis,
  without accessing `SONAR_TOKEN`.

In `Coglatate/Coglatas`, this path admits pushes by the designated maintainer
`NYGsatoshi` (GitHub user ID `285141121`) to matching same-repository PR branches.
Main is analyzed regardless of actor because it is the protected integration
branch. The actor check provides defense in depth because an actor who can
edit and push workflow YAML can also change the check.

Owner direction on October 28 superseded the earlier exact-branch/required-
reviewer environment proposal: keep no environment admission restrictions and
allow administrator bypass. Sonar supplies early findings; a completely clean
Sonar result is not a prerequisite for ordinary merge consideration. Preserve
failed Quality Gate results as FAIL, the existing thresholds, exact-SHA router,
project identity, least-privilege permissions and token handling. This does not
waive other required Product, security or Functional checks, actionable review
findings, or any release/architecture/deployment HOLD.

SonarScanner for .NET builds source code, and its credential can be accessible
to that build despite being injected only into begin/end steps. Same-repository
write access remains trusted under this Owner-selected policy; it does not
provide isolation from a malicious repository writer. Do not extend token-backed
execution to external forks or bot PRs without a separately reviewed design.

This is an event-scoped trade-off: merely opening a PR from a previously
pushed branch does not trigger the `push` scanner again. The next branch
push (or re-running its push workflow after PR creation) will qualify it.
A first run can be marked skipped if the matching PR does not yet exist.

### Angular coverage ingestion

The previous workflow restored and built .NET but generated no application
coverage report. PR #1476 analysis 40710817454/1 uploaded successfully while
its separate Quality Gate reported 0% new-code coverage. Passing unit execution
elsewhere is not an imported coverage measurement.

The trusted analysis job now installs the pinned frontend dependency graph and
runs `npm --prefix frontend run test:coverage` **before** scanner begin or token
injection. Matching `@vitest/coverage-istanbul` and Vitest versions produce LCOV from
the existing complete Angular suite. A failed suite or missing/empty report
stops analysis; `sonar.javascript.lcov.reportPaths` supplies that report to the
scanner. Coverage instrumentation is opt-in; ordinary frontend test commands
are unchanged. No production file is excluded to improve the metric.

Before scanner credentials are injected, the job retains this exact LCOV file
as the `sonar-frontend-coverage` artifact for seven days. The upload uses the
same pinned artifact action as the other native reports and also runs after a
failed collection; a missing file remains an error. Original report bytes,
including zero-hit rows and branch counts, are uploaded without conversion or
filtering. Use the provider's run, source SHA, attempt and artifact digest to
bind a downloaded report, then compare the extracted file's SHA-256 with the
pre-upload digest in the collection log before checking its full source mapping. An uploaded
report from a failed job is diagnostic evidence, not successful coverage or a
passing Quality Gate. This retention step adds no producer or scanner import
and makes no coverage improvement claim.

The reporter roots LCOV source paths at the repository, matching the scanner
rather than Angular's working directory. The earlier V8 candidate `ab873953`
failed its first hosted coverage run40724553982/1 before scanner begin: 1,917
PASS, two30-second cold fixture-hook timeouts in AppShell/FeatureMenu. Its local
full suite had passed, but that did not qualify the failed hosted execution.

Use the supported pinned Istanbul provider without changing any test deadline,
assertion or retry. On the identical complete Angular selection after Main
`50a7d417` integration, all1,919 tests in157 files pass in178.89s. The two cold
fixtures take7.78s/8.09s instead of V8's roughly23s each. All300 LCOV source
paths resolve from the repository root. Current coverage is20,924/24,603 lines
(85.04%),81.13% statements,75.91% branches and78.64% functions. These provider
measurements have their own counters; no old metric is relabeled as the new
provider's result. The earlier baseline path-root correction left every V8
coverage counter byte-identical. Existing actual-shell routing controls passed
15/15 and the architecture source check passed. These local results are not
hosted scanner-ingestion evidence or a promise of the Cloud Quality Gate result.

This imports JavaScript/TypeScript coverage only. It neither supplies C# coverage
nor establishes PostgreSQL, real-backend browser, device, IME or release
acceptance. Actual scanner ingestion and the resulting Cloud measurements must
be checked on the exact published revision. A nonzero local LCOV report does
not promise the unchanged 80% New Code Coverage condition will pass.

### One-time SonarCloud/GitHub activation

1. Verify that the existing SonarCloud project is bound to `Coglatate/Coglatas`
   and retain the official SonarQube Cloud GitHub App integration.
2. In **Administration > Analysis Method**, **disable Automatic Analysis**
   before enabling the CI-based GitHub Actions method. Do not run both
   methods concurrently against this project.
3. Set GitHub Actions **repository variables** `SONAR_PROJECT_KEY` and
   `SONAR_ORGANIZATION` to the exact keys shown in SonarQube Cloud.
   `SONAR_ORGANIZATION` is the **organization key**, not a credential,
   organization-scoped token, or a paid-plan setting. OSS organizations also
   have a key. Open SonarQube Cloud's account menu, view the organizations
   you belong to, and select the organization owning this project; use its
   displayed key (also visible in the `/organizations/<key>` URL).
   The SonarScanner for .NET requires the `/o:<organization-key>` argument
   even on the OSS plan. GitHub Actions variables are created in the
   repository settings and do not require a SonarQube paid subscription.
   The scanner fails closed if either variable is missing.
4. Keep the dedicated GitHub Actions environment `sonarcloud-analysis`.
   Under the October 28 Owner direction above, no deployment branch restrictions
   or required environment reviewers are requested, and administrator bypass is
   allowed. GitHub environment settings require Owner administration; workflow
   success is not evidence that an agent changed those settings.
   **For the OSS plan, use a Personal Access Token (PAT):** in SonarQube
   Cloud, open your account menu > My Account > Security and generate a
   PAT from a user with only the necessary analysis permissions.
   **Scoped Organization Tokens are limited to Team/Enterprise plans**;
   do not require them for OSS or describe the PAT as project-scoped.
   Store the PAT as the GitHub environment **secret** `SONAR_TOKEN`,
   choose a suitable expiry, and rotate it when needed. Enabling environment
   reviewers would mean each deployment must be approved before scanning.
   No token or personal credentials belong in source, pull-request payloads,
   logs, artifacts, or issue comments.
5. Before merging, push a reviewed revision to this PR branch and
   confirm a complete authorized scan (not merely the target-routing job).
   Check its environment acceptance if it fails before runner steps. Merge
   only after repository security checks pass, the SonarCloud analysis method
   is switched, and actual PR analysis completes. Record its separate Quality
   Gate outcome under the Owner advisory direction above. A fresh `main` push after
   merge then verifies the Main scanner.
6. Check the scanner build's `begin` / `build` / `end` logs, the
   SonarCloud analysis revision and the official App-owned GitHub
   Quality Gate. Enable project PR summaries/annotations in SonarCloud
   if those optional decoration settings are not already active.
7. Only require the SonarCloud App check in the repository ruleset after
   it has actually reported on fresh `main` and PR revisions. Do not
   mistake successful repository CI for confirmation of SonarCloud
   processing or decoration.

### Confirmed October 28: malformed server-side multi-criteria exclusion

The current CI-based scanner has progressed **past** the earlier Environment,
identity, and credential checks. At PR #1470 revision
`71f2ef7ac8eeab66ce67fb68d016006f7f69f6dc`, the GitHub Actions
[run #40672756017](https://github.com/NYGsatoshi/Coglatas/actions/runs/40672756017)
completed all of the following:

- Trusted PR routing and `sonarcloud-analysis` environment/runner
- Pinned Scanner for .NET 12.0.0 installation and authenticated `begin`
- `dotnet restore` and Release build (0 errors)
- Loading the **bound** SonarQube Cloud project configuration

The **`end`** step failed *inside scanner preprocessing*, **before
uploading the report**:

```text
ERROR: Issue patterns are misconfigured. File pattern is mandatory
for each entry of 'sonar.issue.ignore.multicriteria'
```

The three repository-defined scope values in `.sonarcloud.properties`
do **not** define `sonar.issue.ignore.multicriteria`; the scanner loads
this invalid multi-value setting from SonarQube Cloud's project-side
analysis configuration. This is **not** a missing `SONAR_TOKEN`, a
bad Organization Key, a failing .NET build, or a Quality Gate rejection.

**Required one-time correction in the existing SonarQube Cloud project:**

The exception for **`docker:S8431` is intentional**. Coglatas uses
version-tag-plus-immutable-digest Docker image references, managed by
Dependabot. SonarSource's September 2026 update recognizes this policy,
but false positives in pull-request analysis have still been reported.
**Do not reset the complete issue-exclusion list or disable the Docker
analyzer to fix the malformed entry.**

1. Open the project identified by `SONAR_PROJECT_KEY`, then
   **Administration > General Settings > Analysis Scope > Issues >
   Ignore Issues on Multiple Criteria**.
2. Edit/retain the `docker:S8431` criterion as exactly this **pair**:

   | UI field | Value |
   | --- | --- |
   | Rule Key Pattern | `docker:S8431` |
   | File Path Pattern | `**/*Dockerfile` |

   The path pattern matches the root `Dockerfile` and all six tracked
   `infra/docker/*.Dockerfile` files, but not the sidecar
   `runtime-prebuilt.Dockerfile.dockerignore`. It suppresses only S8431
   in Dockerfiles; other Docker coding rules and analyzed files remain
   in scope. Do not use `*` for the rule key or `sonar.exclusions` to
   remove Dockerfiles entirely from scanning.
3. Inspect **all other** configured criteria, preserving every legitimate
   existing rule/file pair. Repair or delete only genuinely incomplete
   entries (a rule with a missing file path is enough to abort the scanner).
   Do not use a guessed `**/*` path for a criterion whose intended scope
   is unknown. **Do not select the whole-setting Reset** while this
   S8431 exception or other intentional entries must remain in force.
4. Save. Rerun the current trusted PR branch's `push` analysis, and verify
   that `dotnet-sonarscanner end` completes, the report is uploaded, the
   official GitHub App publishes the Quality Gate, and S8431 is suppressed
   only in the intended Dockerfiles. After merge, validate an actual
   `main` analysis independently.

This is a **project-side** setting. The .NET CI scanner currently imports
only the three approved keys in `.sonarcloud.properties`; adding a
`sonar.issue.ignore.multicriteria` line to that file alone would **not**
apply the setting. Its effective value is not inspectable through this
GitHub-only connector. The repair therefore requires project-admin
access in SonarQube Cloud, without writing token values to source or PRs.

Documentation:
- SonarSource analysis scope:
  https://docs.sonarsource.com/sonarqube-cloud/managing-your-projects/project-analysis/setting-analysis-scope/advanced-exclusions
- SonarSource S8431 policy (September 2026):
  https://community.sonarsource.com/t/sonar-community-roundup-sept-5-11/188147
- SonarSource report of PR false positives (October 2026):
  https://community.sonarsource.com/t/false-positive-in-docker-s8431-during-pr-analysis-when-renovate-json-is-unchanged/190393


### Troubleshooting: scanner job fails before the first step

If the read-only `Resolve trusted analysis target` job is green but
`SonarQube Cloud / .NET and multi-language analysis` is red with **zero**
steps and no assigned runner, the SonarScanner has not started. This is not
an MSBuild, SonarCloud authentication, scanner-version or Quality Gate failure.
First inspect GitHub's job/check annotations and the `sonarcloud-analysis`
environment's deployment-branch and required-reviewer protection rules.

For example, in the actual PR #1470
[run #40595922857, attempt 3](https://github.com/NYGsatoshi/Coglatas/actions/runs/40595922857),
the routing job passed, but the environment-bound scanner job
(`122513708645`) failed before a runner was assigned (zero steps;
runner ID zero). GitHub published two check annotations, but their message
bodies were not accessible through the current repository read tools.
**A branch policy mismatch is a likely diagnosis, not a confirmed error
message.** Validate in GitHub Settings > Environments > sonarcloud-analysis
that the exact pushed branch is permitted and all approval rules are
satisfied; inspect the job's annotations for the definitive reason.

Do not delete the environment, remove its protections, broaden it to
arbitrary branch patterns, or move the token to an unprotected PR job to
get past this failure. Only after GitHub actually schedules the runner
can the scanner's install, restore, begin/build/end, token permissions and
SonarCloud Quality Gate be diagnosed from job logs.

**Activation boundary:** the repository workflow cannot change SonarCloud's
analysis mode, issue-annotation settings or GitHub Actions secret values.
The service-side changes and first successful hosted scanner run remain
external acceptance conditions. Source changes alone are not a completed
scanner restoration.


## Pull-request merge gates

Repository-defined pull-request checks must not gain general repository mutation authority. The CodeQL workflow is the single narrow exception: GitHub's advanced CodeQL setup requires `security-events: write` so SARIF can be published to Code Scanning, while fork `pull_request` runs still receive a read-only `GITHUB_TOKEN` and GitHub explicitly permits Code Scanning result upload for that event.

The active PR-stage gates include:

- backend build/test
- frontend build/test
- security scan
- publication readiness
- ReSharper InspectCode / PR
- CodeQL semantic/data-flow analysis

`Frontend Static Analysis` still emits its named status context but is intentionally a successful no-op marker; ESLint/angular-eslint/Stylelint findings are not merge-blocking under the current suspended policy, including for the maintained Angular Web client.

The SonarQube Quality Gate is supplied by the bound SonarQube Cloud GitHub App after the trusted CI-based scanner uploads an analysis, not by an untrusted pull-request secret workflow or a custom SARIF bridge.

## Main build parallelism

Main CI intentionally has no workflow-level concurrency gate. Build producers receive their own cancel-in-progress concurrency groups so a new main push can start building immediately even while an older main run is still finishing long-running analysis or acceptance consumers.

Main CI runs the authoritative .NET and licensed frontend producer jobs concurrently. The .NET producer also enables MSBuild project-graph parallelism instead of forcing `-m:1`. A small assembler job waits for both producer artifacts, verifies exact source-SHA stamps, builds the final runtime image once, and republishes the existing combined `main-build-artifacts` contract for downstream consumers.

## PR versus main CI

`.github/workflows/ci.yml` is pull-request-only and contains the ReSharper fast lane. It does not run on `main` pushes.

`.github/workflows/main-build-artifacts.yml` is the trusted main-only `Main CI` build/artifact hub. It has no ReSharper job. Main validation fans the trusted build out to Main Test, Main Frontend, Main Security, Qodana Community/Cloud, Performance, real-backend E2E, and image SBOM consumers.

## Pull-request routing and build redistribution

`.github/workflows/ci.yml` evaluates the changed-file graph exactly once in the `CI preflight + route` job. Its routing outputs are passed to the backend and frontend producer jobs, which proxy the relevant values to their dependent required checks. Downstream jobs do not rerun `scripts/ci/route-main-ci-changes.sh`.

The PR workflow centralizes reusable build outputs before downstream checks consume them:

- `dotnet-build` produces the authoritative Release `bin/Release` and `obj` trees once, plus a SHA stamp. `build-test`, ReSharper, and PR security contract validation consume that exact artifact instead of recompiling the ordinary backend graph.
- When SEC-01 / AV-MIG contract validation is routed, the producer runs `dotnet-getdocument` against the already-built `Coglatas.Web.dll` under the synthetic Test-only boundary and publishes the generated OpenAPI document as a separate SHA-stamped artifact; it does not recompile the solution. The PR `security-scan` verifies and executes against the redistributed backend/OpenAPI outputs instead of regenerating the contract. Main keeps the two-pass build-aware deterministic contract generation.
- `frontend-build` installs the Angular dependency graph once for build production, creates the production `frontend/dist/coglatas-web` output and routed Storybook static output, and publishes them as one SHA-stamped artifact. `frontend-test` restores those outputs; production-build and Storybook rebuild workers are disabled there, and Playwright is told to reuse the redistributed host build.

Runner-local package stores are intentionally not redistributed. Consumers may still perform lightweight NuGet/npm installs needed by test or scanner tooling; the expensive compilation outputs are the artifacts being shared.

## ReSharper pull-request policy

`.github/workflows/resharper_pr.yml` is the fast .NET inspection lane. It runs on every pull request targeting `main`, but skips the expensive analysis when the diff contains no .NET source, project, solution, SDK, NuGet, ReSharper, or MSBuild configuration inputs.

The PR workflow builds the Release .NET graph once in the `dotnet-build` producer, packages the resulting `bin/Release` and `obj` trees with an exact-revision SHA stamp, and publishes that archive once per workflow run. `build-test` and the ReSharper reusable workflow consume the same artifact rather than repeating compilation; consumers may perform a lightweight NuGet restore when runner-local package files are required. The ReSharper workflow pins `JetBrains.ReSharper.GlobalTools` to version `2026.2.2`; ordinary C# changes are mapped to their owning projects and passed to `InspectCode` with `--project`, while repository-wide MSBuild/ReSharper configuration changes fall back to the full solution. InspectCode runs with `--severity=WARNING`, `--no-swea`, `--no-build`, and `RunAnalyzers=false`. Compile correctness and Roslyn analyzers remain covered by the authoritative producer/build-test path, while trusted `main` Qodana retains the full build-aware deep inspection. The SARIF guard fails only when a reported issue is located in a file changed by the pull request. The full SARIF report is retained as a short-lived workflow artifact. The lane uses read-only repository permissions and no JetBrains license secret.

## Qodana policy

Qodana uses the `qodana.recommended` profile and additionally enables all inspections whose default JetBrains severity is `ERROR`, `WARNING`, or `WEAK WARNING`. Generated output, dependency directories, test artifacts, runtime data and the inactive legacy frontend scaffold remain excluded; first-party source and tests remain in scope.

Qodana is the trusted-main deep lane rather than the pull-request fast lane. Every main push enters through `Main CI` (`.github/workflows/main-build-artifacts.yml`), which restores the trusted build artifact into both the Community and Cloud Qodana lanes; the standalone Qodana workflows remain manual fallbacks. The temporarily disabled schedules remain disabled.

Historical non-critical debt remains visible rather than making the lane permanently red. The post-processing guard still fails on any Critical finding, any unresolved-symbol finding, project-model/restore/build/SDK/package-resolution failure, missing SARIF output, or Qodana execution failure.
