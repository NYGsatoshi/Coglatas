# MBJ-02 fixed PostgreSQL result receipt

## Problem and boundary

At Main `0eb156a773f8763b4fe7e1c14acead1fd4806560`, the MBJ-02 runner executes `Scope=Issue527` but does not invoke the required-name TRX verifier. The licensed workflow retains `test-results/` only on failure. Successful logs therefore do not provide an independently retained, strictly reconciled eight-fact result.

The migration service already bind-mounts the checkout at `/src`. `--rm` removes its container, **not** the host-bound TRX. This change adds no mount or extraction copy. The existing PostgreSQL facts already require a real connection and fail in CI when it is absent; they do not return an unexecuted success.

## Change

- Keep the exact `Scope=Issue527` selection, test project, Release configuration, logger, existing deadlines, and assertion/fixture/authorization behavior.
- Write raw TRX and SDK output to an exclusive per-run/attempt private directory under `artifacts/mbj02-issue527-private/`, outside the existing failure artifact globs. Do not publish those files.
- Require eight distinct exact fully qualified names, matching result/definition/entry identities, expected assembly paths, individual outcomes, and consistent counters. Reuse `verify-trx-results.sh` with minimum eight and the fixed manifest as an additional gate.
- Project only a bounded 16 KiB closed JSON receipt: current clean checkout SHA, run/attempt, fixed selection, eight outcomes, primary acceptance/test exit codes, TRX and post-test assembly SHA-256, and matching live PostgreSQL version queries before and after the selected tests. No result output, exception, environment, connection string, path, user data, or machine identifier is projected.
- Recompute the projection immediately before publication. Refuse stale source/run metadata, changed raw TRX/DLL, links, malformed/oversized XML, XML entities, duplicate JSON keys, unknown receipt fields, and incorrect field types. Publish only the validated fixed JSON path, on success or failure; a valid failure receipt still fails the gate.
- Preserve the primary test/runner exit code if evidence capture also fails. Missing/invalid producer evidence fails publication; early setup failure or cancellation does not acquire test credit or a fabricated receipt.

`verification=VERIFIED` describes the selected eight facts only. `status=PASS` additionally requires the entire MBJ-02 wrapper to exit successfully. A later browser or persistence-probe failure retains the eight outcomes while the receipt remains `FAIL`. The producer's `acceptanceExitCode` is the primary wrapper exit code; an evidence-only gate failure may make the workflow fail despite that code being zero.

## Evidence limits

The receipt binds current source, real test selection, guarded PostgreSQL execution, and the digest of the TRX-referenced assembly **on disk after the run**. It is not an attestation of the assembly actually loaded by VSTest, compiler reproducibility, or the application image. The version probes observe the configured database service; they are not independent transport capture of every test connection. Source inspection of the unchanged PostgreSQL facts and their connection guard remains part of assessment. A successful receipt is not complete invitation, SEC-17, security architecture, staging, backup, or pilot release acceptance.

## Initial local controls

On the unchanged Main source `0eb156a773f8763b4fe7e1c14acead1fd4806560`, the native pinned SDK 10.0.402 built the test assembly and ran the exact eight selected facts against an exclusively owned PostgreSQL 18.6 container: **8 passed, 0 failed, 0 skipped**, no retry. The real 13,084-byte TRX confirmed the producer's namespace, eight exact FQNs, result/definition/entry linkage, lowercase `storage`, and case-preserving `codeBase`. Raw output remains local and private. This result establishes the fixture format and does not qualify the later tooling commit or the full licensed application/browser lane.

The candidate's focused Python controls cover positive projection/publication; missing, extra, renamed, duplicate, failed, skipped, inconsistent and malformed results; wrong IDs, paths and namespace; DTD/entities/size limits; missing, stale and linked files; source/run/type mismatch; changed DLL/TRX; unknown fields and duplicate JSON keys; primary failure preservation; and a synthetic secret canary confined to private output. Source-bound candidate execution results belong in the PR evidence packet after its final source SHA is fixed.

No production, test fixture, dependency, migration, security policy, release gate, Owner hold, or merge permission changes. Release remains `RELEASE_NO_GO`.

## Independent review corrections

Initial candidate `bb62d3c8cebb8fc80962944983fd7c1cfc4018a0` passed its original 21 controls. Independent review raised the exit-trap status contract: without `errexit`, returning nonzero from an `EXIT` trap does not replace a successful shell exit. The actual runner already enables `set -euo pipefail`; the strengthened control confirms that the original production prefix also exits nonzero in that configuration. Therefore the no-errexit shell reproducer does **not** establish a false-success defect in the original canonical runner. Cleanup now disables its own exit trap and explicitly exits with the evidence failure when the primary command succeeded, removing reliance on implicit `errexit` behavior; existing nonzero primary failures retain precedence. The actual production-prefix control with primary zero and missing evidence remains a positive control for both revisions.

The initial strict XML parser's byte scan also allowed UTF-16 DTD markup through that scan; the additional legacy checker still rejected it, so no PASS escaped. The parser now requires the observed UTF-8 producer format, rejects NUL-interleaved input before XML parsing, and rejects DTD/entities after decoding. Strengthened controls reject a complete otherwise-valid UTF-16 document with an unused entity. Invalid JSON metadata shapes are rejected without exception text. The UTF-16 and malformed-JSON RED controls remain preserved separately from later passing verification. The zero-primary runner control passed on both revisions and is not counted as a causal RED.

At exact initial candidate `bb62d3c8cebb8fc80962944983fd7c1cfc4018a0`, a fresh Release build completed with zero warnings/errors, and the unchanged exact eight facts again passed on owned PostgreSQL 18.6 with zero skips/retries. The actual TRX passed strict reconciliation and the existing checker. The local native harness deliberately supplied exit 125 to the receipt producer to withhold full licensed acceptance; its validated receipt remained `FAIL` with `verification=VERIFIED`. No full application/browser/Compose acceptance result is claimed by that native run.

## Synthetic runtime-image fixture compatibility

PR #1417 first-attempt Performance contract run `40242532585`, attempt 1, job `121317216622`, failed on source `fef498985176a54eeca8333507f235baa35465ca`: the existing 44 runtime artifact controls reported seven failures. A same-source local run reproduced those seven failures. The synthetic wrapper workspace lacked the new relative receipt producer and its inputs, so MBJ-02 exited 2 before the expected successful or failed browser-probe paths. This is a test-fixture integration failure; the initial CI result remains failed.

The fixture now copies the actual producer, fixed manifest and existing verifier into its own committed synthetic checkout and binds evidence identity to that checkout. Its Docker mock supplies an explicitly synthetic eight-result TRX, a marker test assembly, and fixed PostgreSQL version replies at the existing simulated phases. The real producer and consumer execute without bypasses. These fixtures perform no .NET, PostgreSQL, browser or image execution and provide no real backend acceptance credit.

All 44 pre-existing test methods, assertions and expected exit codes remain unchanged. One added protocol control checks current synthetic source/run identity and actual receipt publication for success, browser-probe failure 22, and missing-TRX rejection. The failure case retains eight verified synthetic outcomes while preserving overall `FAIL` and exit 22; the missing-TRX case cannot become a successful receipt. Passing synthetic controls do not waive the failed first-attempt run or qualify the independent protected execution.

## Account-generation fact alignment

Product #2409 added two facts to the unchanged `Scope=Issue527` selection.
They verify that an outdated account snapshot cannot issue a login or invite
session and that a session missed by the bulk revocation query cannot
authenticate. On Main `8aae1a6b36c03f3ab67bbaa109f50a9e4d195da8`, the hosted
runner and PostgreSQL tests exited successfully, while the fixed receipt
rejected the expanded TRX. The published receipt recorded
`INVALID_EVIDENCE` before per-fact reconciliation.

The current manifest requires the original eight exact names plus both
account-generation facts. The strict linkage and counter checks, additional
required-name checker, and synthetic fixtures now agree on ten results.
The original evidence above remains bound to its eight-fact source.


## Current Main recurrence — 2026-12-02

Main `5231da4626402ca1d241397ae82baa1b00c3078d`, [Main CI 46827898536](https://github.com/Coglatate/Coglatas/actions/runs/46827898536), [licensed real-backend job 143280117705](https://github.com/Coglatate/Coglatas/actions/runs/46827898536/job/143280117705) reproduced the receipt failure after successful runtime invite acceptance and PostgreSQL persistence/isolation verification. The published [receipt artifact 15578829414](https://github.com/Coglatate/Coglatas/actions/runs/46827898536/artifacts/15578829414) is 854 bytes; independently downloaded ZIP SHA-256 `f0b9739bd6212cbc6f474e3032132c16dbc4819c79a317342b12ac631ed94b83` matches service metadata. It records the exact source/run/attempt, `acceptanceExitCode=0`, `testExitCode=0`, non-null TRX digest, eight NOT_EVALUATED facts, and `INVALID_EVIDENCE` before any parsed facts, assembly digest or PostgreSQL version were projected. Raw TRX was intentionally unavailable; this new receipt alone does not prove the precise parser predicate.

Current Main's two class-level Issue527 PostgreSQL test classes contain nine and one PostgreSqlFact methods respectively. Their exact ten names match this correction's manifest; the current Main parser still requires eight. This is consistent with the prior exact-source ten-result reproduction documented in #2497. All original eight facts and both account-generation facts remain mandatory. No filter, product behavior, required gate, credential or raw-report publication change. Verify fresh hosted checks and protected MBJ-02 execution after authorized adoption; do not relabel the observed Main failure as a pass.
