#!/usr/bin/env python3
"""Diagnostic-only matched template benchmark. Never a release or scanner receipt."""
import collections
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import statistics
import subprocess
import time

ROOT = Path(__file__).resolve().parents[2]
SELECTED = {
    "TaskV1Pr05KanbanHostedHttpTests": [
        "Config_HostedPostgreSqlPipelineEnforcesCsrfAuthorizationConcurrencyPersistenceAndAtomicSideEffects",
        "Move_HostedPostgreSqlPipelinePersistsCanonicalOrderVersionsCancellationAndAtomicSideEffects",
        "Snapshot_HostedPostgreSqlPipelineEnforcesAuthVisibilityDoneWindowAndMembershipRevocation"
    ],
    "TaskV1Pr05KanbanPostgreSqlTests": [
        "ConcurrentConfigTokensConflictAndRollBackStageAndBoardAtomically",
        "ConcurrentMoveTokensConflictAndRollBackTaskAndBoardAtomically",
        "DefaultSwimlaneMigrationAppliesCleanAndUpgradePreservesExistingBoardAndRollsBackAdditively",
        "SnapshotQueryIsBoundedStableAndUsesFixedQueryCountWithoutPrivateColumns"
    ],
    "TaskV1Pr06GanttHostedHttpTests": [
        "Commands_RealPipelineEnforcesCookieCsrfPermissionsConcurrencyAtomicityAndCanonicalPersistence",
        "Snapshot_RealPipelineHonorsExactActiveDependencyBoundariesWithoutPartialDto",
        "Snapshot_RealPipelineHonorsExactCombinedItemBoundariesWithoutPartialDto",
        "Snapshot_RealPipelineIsCanonicalDuplicateFreeAndSafelyRejectsRevokedArchivedDeletedAndCrossScopeAccess"
    ],
    "TaskV1Pr06GanttPostgreSqlTests": [
        "CompletedParentProjectsCanonicalDerivedProgressAtOneHundred",
        "GanttAggregateVersionsAreOptimisticConcurrencyTokens",
        "GanttVersionMigrationAppliesToEmptyAndPr05UpgradeAndRollsBackAdditively",
        "ProjectGraphRevisionRejectsDependencyCommitAgainstConcurrentlyDeletedNeighbor",
        "SnapshotIsCanonicalBoundedDeterministicAndUsesFixedQueryCount",
        "SnapshotRechecksCombinedBoundWhenRowsAppearAfterCountGate",
        "SnapshotRejectsOverflowBeforeLoadingRowsOrDependencyGraph"
    ],
    "StartupSeedPostgreSqlTests": [
        "DisabledOnPremSeedDoesNotBootstrapAnEmptyDatabase",
        "DisabledOnPremSeedPreservesACustomizedPlanExactly",
        "DisabledOnPremSeedPreservesAnExistingTenantWithoutAddingPlans",
        "ExplicitDevelopmentOnPremLocalAdminStillBootstrapsWithTenantSeedDisabled",
        "ExplicitOnPremSeedStillBootstrapsTheConfiguredTenantAndPlans",
        "LocalAdminFlagDoesNotBootstrapOutsideDevelopment",
        "LocalAdminFlagDoesNotExpandDevelopmentSaaSBootstrap"
    ]
}
SCOPE = "TARGETED_TEMPLATE_DIAGNOSTIC_ONLY_NOT_SONARCLOUD_OR_RELEASE"
PREFIX = "Coglatas.Tests.PostgreSql."


def require(condition, message):
    if not condition:
        raise ValueError(message)


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


def main():
    spec = importlib.util.spec_from_file_location(
        "dotnet_proof", Path(__file__).with_name("verify-sonar-dotnet-coverage.py"))
    require(spec is not None and spec.loader is not None, "Existing native verifier required")
    proof = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(proof)
    native = proof._native_verifier()
    order = os.environ["TRIAL_ORDER"]
    require(order in ("abba", "baab"), "Unknown paired trial order")
    sha = os.environ["TRIAL_SOURCE_SHA"]
    run = os.environ["GITHUB_RUN_ID"]
    attempt = os.environ["GITHUB_RUN_ATTEMPT"]
    require(re.fullmatch(r"[0-9a-f]{40}", sha) and all(
        re.fullmatch(r"[1-9][0-9]*", x) for x in (run, attempt)), "Invalid trial identity")
    tree, _ = native.git_reader(ROOT, Path("/usr/bin/git"), sha)
    require(os.environ["GITHUB_WORKSPACE"] == str(ROOT), "Unexpected checkout")
    expected = collections.Counter(
        (PREFIX + cls, method, PREFIX + cls + "." + method)
        for cls, methods in SELECTED.items() for method in methods)
    require(sum(expected.values()) == 25 and len(expected) == 25, "Selection drift")
    selection = "|".join("FullyQualifiedName=" + key[2] for key in sorted(expected))
    tracked = {x.decode("utf-8") for x in subprocess.check_output(
        ["/usr/bin/git", "ls-files", "-z", "--", "src", "tools"], cwd=ROOT).split(b"\0")
        if x.endswith(b".cs")}
    container = os.environ["POSTGRES_CONTAINER"]
    require(re.fullmatch(r"[0-9a-f]{64}", container), "Invalid isolated service identity")
    output = ROOT / "artifacts/sonar-template-paired-trial"
    output.mkdir(parents=True, exist_ok=False)

    def check_isolation():
        count = subprocess.check_output(
            ["docker", "exec", container, "psql", "-X", "-v", "ON_ERROR_STOP=1",
             "-U", "coglatas_ci", "-d", "coglatas_ci", "-Atc",
             "SELECT count(*) FROM pg_catalog.pg_database WHERE "
             "starts_with(datname, 'coglatas_test_template_') OR "
             "starts_with(datname, 'coglatas_taskv1_migration_')"],
            text=True, timeout=30).strip()
        require(count == "0", "Residual owned test database")

    def binaries():
        result = {}
        for name, project in native.ASSEMBLIES.items():
            for ext in ("dll", "pdb"):
                path = "bin/Release/net11.0/" + name + "." + ext
                actual = native.owned_bytes(ROOT, "tests/Coglatas.Tests/" + path)
                require(actual == native.owned_bytes(ROOT, project + "/" + path),
                        "Executed assembly differs from project output")
                result[name + "." + ext] = digest(actual)
        return result

    initial = binaries()
    source_check = ["/usr/bin/git", "diff", "--quiet", "HEAD", "--", "src", "tools", "tests"]
    subprocess.run(source_check, cwd=ROOT, check=True)
    check_isolation()
    samples = []
    reference_points = None
    for number, arm in enumerate(order, 1):
        mode = "false" if arm == "a" else "true"
        folder = output / (str(number) + "-" + arm)
        folder.mkdir()
        env = dict(os.environ, COGLATAS_TEST_USE_MIGRATED_TEMPLATE=mode)
        command = ["dotnet", "test", "tests/Coglatas.Tests/Coglatas.Tests.csproj",
                   "--configuration", "Release", "--no-build", "--no-restore",
                   "--disable-build-servers", "-m:1", "--collect", "XPlat Code Coverage;Format=opencover",
                   "--filter", selection, "--logger", "trx;LogFileName=backend-tests.trx",
                   "--results-directory", str(folder.relative_to(ROOT))]
        require(binaries() == initial, "Binary identity changed before sample")
        start = time.monotonic()
        subprocess.run(command, cwd=ROOT, env=env, check=True, timeout=600)
        elapsed = round(time.monotonic() - start, 3)
        check_isolation()
        subprocess.run(source_check, cwd=ROOT, check=True)
        require(binaries() == initial, "Binary identity changed after sample")
        trx = native.owned_bytes(ROOT, (folder / "backend-tests.trx").relative_to(ROOT).as_posix())
        tests = proof.trx_identities(trx, ROOT)
        require(tests == expected, "Executed test selection differs")
        report, copies = proof.select_collector_report(folder)
        raw = native.owned_bytes(ROOT, report.relative_to(ROOT).as_posix())
        points = proof.native_source_points(raw, ROOT, tracked)
        if reference_points is None:
            reference_points = points
        common = reference_points.keys() & points.keys()
        counts = {"missing": len(reference_points.keys() - points.keys()),
                  "extra": len(points.keys() - reference_points.keys()),
                  "changedHitState": sum(reference_points[k] != points[k] for k in common)}
        sample = {"index": number, "arm": arm, "templateEnabled": mode == "true",
                  "seconds": elapsed, "passedTests": sum(tests.values()),
                  "coveragePoints": len(points), "coverageDifferences": counts,
                  "trxSha256": digest(trx), "reportSha256": digest(raw),
                  "collectorReport": report.relative_to(output).as_posix(),
                  "identicalVSTestCopies": copies, "residualDatabases": 0}
        samples.append(sample)
        (folder / "sample.json").write_text(json.dumps(sample, indent=2) + "\n", encoding="utf-8")
        print(json.dumps(sample, sort_keys=True), flush=True)

    require(len(samples) == 4, "Incomplete paired trial")
    a = [v["seconds"] for v in samples if v["arm"] == "a"]
    b = [v["seconds"] for v in samples if v["arm"] == "b"]
    equivalent = all(not any(v["coverageDifferences"].values()) for v in samples)
    result = {"scope": SCOPE, "sourceSha": sha, "treeSha": tree, "runId": run,
              "attempt": attempt, "order": order, "binaryDigests": initial,
              "selection": selection, "samples": samples, "exactPointEquivalence": equivalent,
              "controlMedianSeconds": statistics.median(a),
              "templateMedianSeconds": statistics.median(b),
              "admission": "DIAGNOSTIC_ONLY"}
    (output / "trial.json").write_text(json.dumps(result, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(json.dumps(result, sort_keys=True))
    require(equivalent, "Targeted native coverage differs; no performance qualification")


if __name__ == "__main__":
    main()
