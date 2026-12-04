# MQ-08 experiment: narrow Main frontend transfer

Refs [#2453](https://github.com/Coglatate/Coglatas/issues/2453), [#2445](https://github.com/Coglatate/Coglatas/issues/2445).
This is a candidate, not a proven optimization or live rollout. It changes only the
Main frontend validation input transport, not its execution or required gate.

## Observation

For landed Main `786cd31d978c1babb672b0df3171940fde5fa02c`, [Main CI run 46606188836](https://github.com/Coglatate/Coglatas/actions/runs/46606188836)
published combined artifact ID 15466482525 (495,714,736 bytes, 7 days) and
frontend producer ID 15467035168 (111,421,763 bytes, 1 day). The Main frontend
consumer downloaded the combined artifact in 11 seconds. The difference is
384,292,973 bytes (77.5% of the combined ZIP size), not a measured wall-time gain.
The complete Main run failed actual SEC-04 and MBJ-02; its green native group
did not provide equivalent evidence. Keep all Main validation.

## Proposed boundary

- On attempt 1 of the authoritative Main push, require the successful
  Main frontend producer and successful combined assembler. The producer
  publishes its upload ID, TAR digest, source SHA, run ID and producing attempt
  via existing same-run job outputs. Select the exact ID, require the pinned
  download action's service digest check to fail on mismatch, verify the TAR
  digest before restore and use the existing source-stamp/payload restore.
- Keep the existing combined artifact and all other consumers. Main frontend
  waits for the assembler as before; no scheduling improvement is claimed.
- On all reruns, use the existing combined artifact path (7-day retention).
  The 1-day producer artifact may be expired or from an earlier attempt.
  No additional storage retention is introduced.
- On initial-attempt missing producer identity, missing download, corrupt
  archive or wrong source, fail the lane; never silently fall back or
  inherit an earlier test result. A runner delayed beyond the producer's
  retention may need a normal rerun using the combined artifact.
- No token, API write, cross-run download or new permissions. All existing
  Main prerequisite gates, full frontend tests and evidence publication
  remain. The candidate relies on trusted same-run outputs and exact-ID
  artifact transport, not arbitrary artifact IDs from external input.

## Verification plan and rollback

Run `python3 -B scripts/ci/test-main-check-results.py` in the existing
Publication Readiness gate. Tests cover trusted selection, rerun compatibility,
wrong/missing source/run/attempt/ID/digest, corruption, missing archive and
actual workflow topology. These fixtures do not run the protected Main
producer or prove GitHub upload/download behavior. Also run the existing Main
runtime-artifact and release-evidence controls.

Before claiming benefit, obtain independent review and compare real, source-bound
Main observations with identical route, toolchain, runner and cache conditions.
Record archive bytes, packaging/hash overhead, upload/download/verification,
full test identities/outcomes, job time, entire critical path and summed
execution minutes. Verify failed-job-only retry, unavailable producer, corrupt
download and failed downstream validation remain fail-closed. Preserve the
original evidence and explicitly record unfavorable observations. The initial
attempt now requires the producer artifact to be available; do not claim
operational equivalence before verifying that behavior. Revert the focused
change to restore the combined-only transfer if correctness or net cost regresses.
Leave MQ-08 open pending live evidence.
