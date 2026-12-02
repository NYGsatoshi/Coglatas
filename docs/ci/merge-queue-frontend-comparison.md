# MQ-05 reference repeatability comparison

Refs #2450 and #1736; stacked on #2503. Observation only. The existing
single-worker, two-retry full reference suite and all gate settings remain
unchanged. This is not the prior optional sharding experiment and does not
approve sharding.

## Actual retained reference

PR #2503, head `4fb003100b12bcbd942036c4ca6171ef662ce233`, run
[46652340025](https://github.com/Coglatate/Coglatas/actions/runs/46652340025)
attempt 1, tested merge checkout `0eefad1b214761d6e694bfa6c8c33645c1395e1a`.
[Frontend job 142663124101](https://github.com/Coglatate/Coglatas/actions/runs/46652340025/job/142663124101)
passed, including evidence validation and upload.

- Observation artifact ID 15492860554, 43,399 bytes; downloaded ZIP SHA-256
  matched service digest `0ee83c810640687c583eda03f6526860312e4b49bfaa7cab818cf3b5d5c041f4`.
  Contains only lanes.json and observation.json. The receipts identify the
  same checkout, run, attempt and frontend job key.
- Roster digest `28ff91043b863cf818613dbc9ac382c98f0ab74a416424baaa71b3e9732843f7`,
  474 native hashed identities, 237 per Chromium project; 461 expected
  successes, 13 skips, zero retries, zero global errors, exit 0.
  Two declaration-time skipped expectations; runtime skip evidence remains
  distinct from discovery.
- Unit lane 420,127 ms; static lane 60,170 ms; Playwright lane 1,145,429 ms;
  browser reporter execution 1,070,132.888 ms. All lane exits 0. Evidence
  contract step took 47 s, validation and upload 1 s each. Not a matched
  comparison to the old baseline.
- Producer job 142661328797 uploaded frontend-build-artifacts ID 15490411341,
  service digest `673e3db2efdb059dbd468808b4b684cf9d1be69b5e00da3b258be2bcac3130cb`,
  at 13:09:11 UTC; actual same-run download/restore succeeded. Raw producer
  ZIP has not been independently revalidated; keep NOT_VERIFIED.
  Retention: observation expires Dec 8; producer expires Dec 2 UTC.

## Compare the unchanged reference

From a checkout of this reviewed script, extract only the two bounded
observation.json files from separately verified artifact ZIPs. Verify the
service digest, numeric run/job identity, producing attempt, successful
validation/upload and actual tested checkout (PR head can differ).
Create an expected.json compact single-line JSON object with newline, with
exact keys reference and candidate, each holding sourceSha, frontendBuildSha,
runId (string), runAttempt (integer), jobKey (frontend-test).
Derive these independently from service/job and checkout records, not from
the observation being checked.

```sh
node scripts/ci/compare-frontend-observations.mjs reference.json candidate.json expected.json
```

The script uses the existing strict closed observation validator; a reused
session or run/attempt is rejected. It compares canonical roster IDs,
declaration expectations/skip digests, execution outcomes, final expectations
and every attempt's retry/status/expected status/skip digests. Same counts
are not enough. It reports raw timing deltas, not speedups. A changed source
or environment is unmatched, even with identical shape. Retry/flaky/failure/
interruption and global errors prevent a clean repeatability result even
when both samples agree. Existing declared/runtime skips remain recorded;
equality does not authorize them.

Exit 0 means same-source, same recorded environment/settings and clean
identical execution shape; 2 means drift, adverse or unmatched evidence;
1 means invalid input. None of these is a release, gate or experiment
authorization. The script does not independently authenticate the artifact
or quantify runner/cache contention. It deliberately validates the original
one-worker configuration only. A future sharding experiment must first
satisfy #1736, with its own reviewed source mapping and union validator.
No workflow changes or new CI admission rule are included in this follow-up.
