# MQ-06: same-run PR Security build experiment

Refs #2451 and #2445. This candidate changes only the PR CI Security runtime image producer/consumer path. Main's prebuilt image path is the precedent, not a modified workflow. No dependency cache or test verdict is reused.

## Hypothesis and existing costs

The existing Security job already downloads the same-run .NET build for SEC-01/AV-MIG. It then independently recompiles Web inside the security runtime image. The full image step took 84, 82, 62 and 55 seconds in the available observations (runs 46576525250, 46620732958, 46648917489 and 46652340025). These are whole-step durations, not saved compilation time. The measured native group skipped full Security; no general queue improvement follows.

## Admission and scope

When security_compose is true, require the successful existing dotnet-build job and AV-MIG route. The producer exports the exact upload artifact ID and digest, raw TAR digest, checked-out SHA, producing attempt, SDK and platform. Read-only GitHub service metadata binds the selected ID to the same workflow/run, successful named producer and upload interval, including an explicit earlier producing attempt on a partial retry. The pinned download action verifies the service ZIP digest. Before extraction, check the raw TAR digest, both source stamps, allowlisted project output roots, required assemblies and metadata, uniqueness, regular member types, and absence of existing outputs. Source checkout and platform/SDK are checked before use. A fresh isolated image context contains tracked source inputs and the verified Release outputs, not host obj or untracked workspace files. The existing pinned prebuilt Dockerfile restores tools/dependencies and performs EF initialization and the non-root check; it does not rebuild Web. AV-MIG-only non-runtime consumption remains unchanged.

This is a same-run CI binding, not an independently signed supply-chain attestation. A missing producer output, metadata inconsistency, archive error or context failure fails the Security gate, with no cache-derived success or automatic fallback. Preserve all six registered gates, the existing real scanner lanes, Functional/actor execution and permissions restricted to read. Only Security metadata lookup needs actions: read. No main or release artifact is consumed.

## Verification

Run:
- python3 -B scripts/ci/test-pr-security-build-evidence.py
- bash scripts/ci/test-route-main-ci-changes.sh
- python3 -B scripts/ci/check-required-pr-checks.py
- python3 -B scripts/ci/test-required-pr-checks.py
- python3 -B scripts/ci/test-main-runtime-artifact.py
- node --test tests/ui/actor-replacement-runner.node-test.mjs

The expanded synthetic tests execute the actual admission step command against an isolated checkout (valid and corrupt transport) and execute the actual runtime step with the checked-in parallel runner and simulated leaf smoke commands (successful and failed core/Schemathesis/ZAP lanes). They also assert actual workflow step ordering, exact-ID digest rejection and absence of failure swallowing. These are process and topology tests, not real hosted transport-failure injection, Docker/scanner or actor-journey execution. Compare full-Security cold/warm reference and candidate at identical product source and toolchain, measuring producer hash, metadata/download/restore/context, image assembly, total job-minutes and final required-gate latency. Preserve failure controls, exact test scope and matched receipts. Do not infer savings from the historical step durations or claim #2451 complete from a green PR alone.

Rollback: revert this focused change as a unit, including the producer outputs, admission and runtime route. The prior independent image build and original artifact consumption remain the reference. Do not change branch protection or skip tests.
