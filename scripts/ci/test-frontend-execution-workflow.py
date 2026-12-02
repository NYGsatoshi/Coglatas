#!/usr/bin/env python3
"""Check the actual workflow's observation ownership and failure propagation."""

from copy import deepcopy
import json
from pathlib import Path
import subprocess
import unittest

from required_check_contract import _jobs


ROOT = Path(__file__).resolve().parents[2]
FLAGS = {
    "FRONTEND_BUILD": "false",
    "FRONTEND_UNIT": "${{ needs.frontend-build.outputs.frontend_unit }}",
    "FRONTEND_ARCHITECTURE": "${{ needs.frontend-build.outputs.frontend_architecture }}",
    "FRONTEND_LICENSE_GUARD": "${{ needs.frontend-build.outputs.frontend_license_guard }}",
    "FRONTEND_STORYBOOK": "false",
    "FRONTEND_PLAYWRIGHT": "${{ needs.frontend-build.outputs.frontend_playwright }}",
}
UPLOAD = "Upload validated frontend execution observations"


def attempt_name(name):
    return "${{ github.run_attempt == '1' && '" + name + "' || format('" + name + "-attempt-{0}', github.run_attempt) }}"


def errors(job):
    result = []
    steps = job.get("steps", [])
    by_name = {step.get("name"): step for step in steps}
    contracts = by_name.get("Test frontend execution evidence contracts", {})
    checks = by_name.get("Run frontend checks in parallel", {})
    collect = by_name.get("Validate frontend execution observations", {})
    upload = by_name.get(UPLOAD, {})
    for label, step in (("contracts", contracts), ("checks", checks), ("collect", collect), ("upload", upload)):
        if not step or step.get("continue-on-error", False) is not False:
            result.append(label + ": errors must fail the owning gate")
    if job.get("continue-on-error", False) is not False:
        result.append("job errors must fail the owning gate")
    if checks.get("id") != "frontend-checks" or checks.get("run") != "bash scripts/ci/run-frontend-parallel.sh":
        result.append("existing full lane command must own execution")
    if checks.get("env", {}).get("COGLATAS_FRONTEND_EXECUTION_EVIDENCE") != "1":
        result.append("execution observations must be enabled")
    if {key: checks.get("env", {}).get(key) for key in FLAGS} != FLAGS or collect.get("env") != FLAGS:
        result.append("producer and collector must bind the same routed selection")
    if collect.get("id") != "collect-frontend-execution" or collect.get("run") != "node scripts/ci/collect-frontend-execution.mjs":
        result.append("independent host validation is required")
    if collect.get("if") != "always() && needs.frontend-build.outputs.frontend == 'true' && steps.frontend-checks.outcome != 'skipped'":
        result.append("validation must run after attempted success or failure")
    if upload.get("if") != "always() && steps.collect-frontend-execution.outcome == 'success'":
        result.append("only successful validation authorizes upload, even after test failure")
    if upload.get("uses") != "actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a":
        result.append("reviewed artifact uploader is required")
    if upload.get("with") != {
        "name": attempt_name("frontend-execution-observations"),
        "path": "artifacts/frontend-execution-validated/*.json",
        "if-no-files-found": "error", "retention-days": "7",
    }:
        result.append("upload only checked snapshots and fail on absent files")
    required_tests = [
        "scripts/ci/test-frontend-lane-evidence.py",
        "scripts/ci/test-frontend-execution-workflow.py",
        "scripts/ci/test-mvp-a-required-a11y-tests.py",
        "tests/ui/frontend-execution-evidence.node-test.mjs",
        "tests/ui/frontend-execution-reporter.node-test.mjs",
        "tests/ui/frontend-execution-collection.node-test.mjs",
    ]
    if any(path not in contracts.get("run", "") for path in required_tests):
        result.append("native process and negative controls must execute in CI")
    if contracts.get("if") != checks.get("if") or checks.get("if") != "needs.frontend-build.outputs.frontend == 'true'":
        result.append("contracts and existing execution must share the producer route")
    positions = [steps.index(step) for step in (contracts, checks, collect, upload) if step in steps]
    if len(positions) != 4 or positions != sorted(positions):
        result.append("validation and upload must follow the real execution")
    return result


class FrontendExecutionWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.jobs = _jobs((ROOT / ".github/workflows/ci.yml").read_text())
        cls.job = cls.jobs["frontend-test"]

    def test_actual_workflow_requires_checked_observations(self):
        self.assertEqual(errors(self.job), [])

    def test_upload_failure_or_empty_output_cannot_be_demoted(self):
        for mutation in ("continue", "empty", "raw", "success-only", "no-validation", "job-continue"):
            with self.subTest(mutation=mutation):
                job = deepcopy(self.job)
                upload = next(step for step in job["steps"] if step.get("name") == UPLOAD)
                if mutation == "continue":
                    upload["continue-on-error"] = True
                elif mutation == "empty":
                    upload["with"]["if-no-files-found"] = "ignore"
                elif mutation == "raw":
                    upload["with"]["path"] = "artifacts/frontend-execution/*.json"
                elif mutation == "success-only":
                    upload["if"] = "success()"
                elif mutation == "no-validation":
                    upload["if"] = "always()"
                else:
                    job["continue-on-error"] = True
                self.assertTrue(errors(job))

    def test_missing_collector_or_selected_scope_mismatch_is_detected(self):
        for mutation in ("missing", "selection", "failure-skipped", "ignored", "missing-native-control"):
            with self.subTest(mutation=mutation):
                job = deepcopy(self.job)
                collect = next(step for step in job["steps"] if step.get("id") == "collect-frontend-execution")
                if mutation == "missing":
                    job["steps"].remove(collect)
                elif mutation == "selection":
                    collect["env"]["FRONTEND_PLAYWRIGHT"] = "false"
                elif mutation == "failure-skipped":
                    collect["if"] = "success()"
                elif mutation == "ignored":
                    collect["continue-on-error"] = True
                else:
                    contracts = next(step for step in job["steps"] if step.get("name") == "Test frontend execution evidence contracts")
                    contracts["run"] = contracts["run"].replace("tests/ui/frontend-execution-reporter.node-test.mjs", "")
                self.assertTrue(errors(job))

    def test_existing_group_search_and_browser_failure_evidence_remains_owned(self):
        steps = self.job["steps"]
        for scope in ("group-keyboard", "search-drawer"):
            with self.subTest(scope=scope):
                collect = next(step for step in steps if step.get("id") == f"collect-{scope}-observations")
                self.assertEqual(collect["if"], "always() && needs.frontend-build.outputs.frontend_playwright == 'true'")
                self.assertEqual(collect["run"], f"node scripts/ci/collect-{scope}-observations.mjs")
                upload = next(step for step in steps if step.get("with", {}).get("name") == attempt_name(f"{scope}-observations"))
                self.assertEqual(upload["with"]["path"], f"artifacts/{scope}-observation-validated/*.json")
                self.assertIn(f"steps.collect-{scope}-observations.outcome == 'success'", upload["if"])
                self.assertTrue(upload["if"].startswith("always() && "))
        failure = next(step for step in steps if step.get("with", {}).get("name") == attempt_name("playwright-ui-test-artifacts"))
        self.assertEqual(failure["if"], "failure() && needs.frontend-build.outputs.frontend_playwright == 'true'")
        self.assertEqual(failure["with"]["path"].splitlines(), ["playwright-report/", "test-results/"])

    def test_each_frontend_artifact_preserves_attempt_one_and_isolates_reruns(self):
        expected = {
            UPLOAD: "frontend-execution-observations",
            "Upload browser artifacts on failure": "playwright-ui-test-artifacts",
            "Upload validated Group keyboard observations even after a retry succeeds": "group-keyboard-observations",
            "Upload validated Search drawer observations even after a retry succeeds": "search-drawer-observations",
        }
        uploads = [step for step in self.job["steps"]
                   if step.get("uses", "").startswith("actions/upload-artifact@")]
        self.assertEqual(len(uploads), len(expected))
        self.assertEqual({step["name"] for step in uploads}, set(expected))
        for step in uploads:
            with self.subTest(step=step["name"]):
                self.assertEqual(step["with"]["name"], attempt_name(expected[step["name"]]))
                self.assertNotIn("overwrite", step["with"])

    def test_observation_opt_in_belongs_only_to_existing_frontend_gate(self):
        owners = [(name, step.get("name")) for name, job in self.jobs.items() for step in job.get("steps", [])
                  if "COGLATAS_FRONTEND_EXECUTION_EVIDENCE" in step.get("env", {})]
        self.assertEqual(owners, [("frontend-test", "Run frontend checks in parallel")])

    def test_compose_forwards_only_source_run_and_job_metadata_with_opt_in_default_off(self):
        parser = ROOT / "scripts/ci/workflow-trust-boundaries-lib.rb"
        value = subprocess.run([
            "ruby", "-E", "UTF-8", "-r", str(parser), "-e",
            "puts JSON.generate(WorkflowYamlParser.parse_text(STDIN.read, 'compose').to_data)",
        ], input=(ROOT / "infra/compose/dev/playwright.yml").read_text(), text=True,
            capture_output=True, check=True, timeout=30)
        service = json.loads(value.stdout)["services"]["angular-playwright"]
        environment = service["environment"]
        self.assertEqual(environment["COGLATAS_FRONTEND_EXECUTION_EVIDENCE"], "${COGLATAS_FRONTEND_EXECUTION_EVIDENCE:-0}")
        for name in ("GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT", "GITHUB_JOB"):
            self.assertEqual(environment[name], "${" + name + ":-}")
        self.assertEqual(set(environment), {
            "CI", "PLAYWRIGHT_SKIP_BUILD", "NPM_CI_ATTEMPTS", "COGLATAS_PLAYWRIGHT_REUSE_HOST_BUILD",
            "COGLATAS_FRONTEND_EXECUTION_EVIDENCE", "GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT", "GITHUB_JOB",
        })
        self.assertIn("npm run test:ui:angular", service["command"])
        self.assertEqual(service["network_mode"], "bridge")


if __name__ == "__main__":
    unittest.main()
