#!/usr/bin/env python3
"""Execute required-check Bash from the real workflows at its command boundaries.

These local contracts do not emulate the Actions scheduler or execute scanners.
Git ancestry, route CLI calls, the assurance policy, and gate Bash remain real;
only Docker and API governance/fault injection are controlled external commands.
"""
from __future__ import annotations

import copy
import datetime as dt
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest

import required_check_contract as contract


ROOT = Path(__file__).resolve().parents[2]
CI = ".github/workflows/ci.yml"
PUBLICATION = ".github/workflows/publication-readiness.yml"
PERFORMANCE = ".github/workflows/performance-api.yml"
SHA = "a" * 40
INVALID_STATES = ("failure", "cancelled", "skipped", "", "unknown")
INVALID_FLAGS = ("", "unknown", "TRUE", "false ", None)
GUARDS = {
    "build-test": ("dotnet-build", "Require successful build producer", (
        "backend", "backend_ef", "backend_tests",
    )),
    "frontend-test": ("frontend-build", "Require successful frontend producer", (
        "frontend", "frontend_build", "frontend_unit", "frontend_architecture",
        "frontend_license_guard", "frontend_storybook", "frontend_playwright",
    )),
    "security-scan": ("dotnet-build", "Require successful build producer", (
        "security", "security_dotnet", "security_compose", "security_image",
        "avmig_contract", "avmig_selftests",
    )),
}


SECURITY_BUILD_METADATA = {
    "security_build_id": "${{ steps.publish-dotnet.outputs.artifact-id }}",
    "security_build_digest": "${{ steps.publish-dotnet.outputs.artifact-digest }}",
    "security_build_tar_digest": "${{ steps.security-build-receipt.outputs.security_tar_digest }}",
    "security_build_source": "${{ steps.security-build-receipt.outputs.security_source }}",
    "security_build_attempt": "${{ steps.security-build-receipt.outputs.security_attempt }}",
    "security_build_sdk": "${{ steps.security-build-receipt.outputs.security_sdk }}",
    "security_build_platform": "${{ steps.security-build-receipt.outputs.security_platform }}",
}


@lru_cache(maxsize=None)
def workflow_jobs(relative: str) -> dict:
    return contract._jobs((ROOT / relative).read_text(encoding="utf-8"))


def workflow_step(relative: str, job: str, name: str) -> dict:
    matches = [step for step in workflow_jobs(relative)[job]["steps"] if step.get("name") == name]
    if len(matches) != 1:
        raise AssertionError(f"Expected exactly one {relative}/{job} step named {name!r}")
    return matches[0]


class WorkflowBashTests(unittest.TestCase):
    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.work = Path(temporary.name)

    def execute(self, step: dict, values: dict) -> subprocess.CompletedProcess:
        environment = os.environ.copy()
        environment.update({
            "GITHUB_SHA": SHA,
            "GITHUB_OUTPUT": str(self.work / "outputs"),
            "GITHUB_STEP_SUMMARY": str(self.work / "summary"),
            "PYTHONDONTWRITEBYTECODE": "1",
        })
        for name, value in values.items():
            if value is None:
                environment.pop(name, None)
            else:
                environment[name] = value
        return subprocess.run(
            ["bash", "--noprofile", "--norc", "-e", "-o", "pipefail"],
            input=step["run"], cwd=self.work, env=environment,
            text=True, capture_output=True, timeout=30, check=False,
        )

    def assert_exit(self, step: dict, values: dict, *, success: bool) -> subprocess.CompletedProcess:
        result = self.execute(step, values)
        self.assertEqual(success, result.returncode == 0, result.stdout + result.stderr)
        return result

    def git(self, *arguments: str) -> str:
        return subprocess.run(
            ["git", *arguments], cwd=self.work, text=True, capture_output=True,
            timeout=10, check=True,
        ).stdout.strip()

    def commit_file(self, name: str, contents: str) -> str:
        path = self.work / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(contents, encoding="utf-8")
        self.git("add", "--", name)
        self.git("commit", "-qm", "Workflow boundary test")
        return self.git("rev-parse", "HEAD")

    def group_history(self) -> tuple[str, str, str]:
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.name", "Workflow Gate Test")
        self.git("config", "user.email", "workflow-gate@example.invalid")
        base = self.commit_file("README.md", "Base\n")
        first = self.commit_file("src/Example.cs", "// First group member\n")
        head = self.commit_file("docs/second.md", "Second group member\n")
        return base, first, head

    def link_performance_scripts(self) -> None:
        (self.work / "scripts").mkdir(exist_ok=True)
        (self.work / "scripts/performance").symlink_to(ROOT / "scripts/performance", target_is_directory=True)


class ProducerGateTests(WorkflowBashTests):
    @staticmethod
    def guard_inputs(context: str, selected: str = "true") -> dict:
        return {"PRODUCER_RESULT": "success"} | {
            f"ROUTE_{name.upper()}": selected for name in GUARDS[context][2]
        }

    def test_selected_and_intentionally_unselected_routes_keep_the_gate(self) -> None:
        for context, (_, name, _) in GUARDS.items():
            for selected in ("true", "false"):
                with self.subTest(context=context, selected=selected):
                    self.assert_exit(workflow_step(CI, context, name), self.guard_inputs(context, selected), success=True)
        # Functional reuse can need a build without unit tests; a manifest can
        # need one security lane without the live scanner/contract lanes.
        for context, selected in {
            "build-test": ("backend",),
            "frontend-test": ("frontend", "frontend_build"),
            "security-scan": ("security", "security_dotnet"),
        }.items():
            with self.subTest(context=context, selected=selected):
                values = self.guard_inputs(context, "false") | {f"ROUTE_{flag.upper()}": "true" for flag in selected}
                self.assert_exit(workflow_step(CI, context, GUARDS[context][1]), values, success=True)

    def test_every_producer_rejects_failed_cancelled_skipped_missing_or_unknown_results(self) -> None:
        for context, (_, name, _) in GUARDS.items():
            for result in (*INVALID_STATES, None):
                with self.subTest(context=context, result=result):
                    self.assert_exit(workflow_step(CI, context, name),
                                     self.guard_inputs(context) | {"PRODUCER_RESULT": result}, success=False)

    def test_missing_or_malformed_route_flags_cannot_certify_an_exemption(self) -> None:
        for context, (_, name, flags) in GUARDS.items():
            for flag in flags:
                for value in INVALID_FLAGS:
                    with self.subTest(context=context, flag=flag, value=value):
                        self.assert_exit(workflow_step(CI, context, name),
                                         self.guard_inputs(context, "false") | {f"ROUTE_{flag.upper()}": value},
                                         success=False)

    def test_guards_validate_every_consumed_boolean_and_bind_real_producer_outputs(self) -> None:
        for context, (producer, name, flags) in GUARDS.items():
            with self.subTest(context=context):
                job = workflow_jobs(CI)[context]
                step = workflow_step(CI, context, name)
                expected = {"PRODUCER_RESULT": f"${{{{ needs.{producer}.result }}}}"} | {
                    f"ROUTE_{flag.upper()}": f"${{{{ needs.{producer}.outputs.{flag} }}}}" for flag in flags
                }
                self.assertEqual(expected, step["env"])
                self.assertNotIn("if", step)
                self.assertNotIn("continue-on-error", step)
                self.assertEqual(step, job["steps"][0])
                consumed = set(re.findall(rf"needs\.{re.escape(producer)}\.outputs\.([a-z_]+)",
                                          json.dumps(job["steps"][1:])))
                consumed -= {"backend_test_scope", "backend_test_filter"}
                # Runtime admission consumes typed producer identity, not
                # routing booleans. The exact inventory/bindings have their
                # own fail-closed test below; unknown outputs still fail.
                metadata = set(SECURITY_BUILD_METADATA) if context == "security-scan" else set()
                self.assertEqual(set(flags) | metadata, consumed)

    def test_security_metadata_is_bound_to_exact_producer_and_admission_steps(self) -> None:
        jobs = workflow_jobs(CI)
        producer = jobs["dotnet-build"]
        self.assertEqual(
            SECURITY_BUILD_METADATA,
            {key: value for key, value in producer["outputs"].items() if key.startswith("security_build_")},
        )
        receipt = workflow_step(CI, "dotnet-build", "Record Security build input identity")
        upload = workflow_step(CI, "dotnet-build", "Publish shared .NET build artifact")
        self.assertEqual("security-build-receipt", receipt["id"])
        self.assertEqual("steps.scope.outputs.built == 'true' && needs.changes.outputs.security_compose == 'true'",
                         receipt["if"])
        self.assertEqual("publish-dotnet", upload["id"])
        self.assertEqual("steps.scope.outputs.built == 'true'", upload["if"])
        for step in (receipt, upload):
            self.assertNotIn("continue-on-error", step)
        metadata_step = workflow_step(CI, "security-scan", "Bind exact same-run Security build producer")
        download = workflow_step(CI, "security-scan", "Download exact same-run Security build")
        restore = workflow_step(CI, "security-scan", "Admit Security build and prepare prebuilt image context")
        self.assertEqual({
            "GH_TOKEN": "${{ github.token }}",
            "PRODUCER_ARTIFACT_ID": "${{ needs.dotnet-build.outputs.security_build_id }}",
            "PRODUCER_ATTEMPT": "${{ needs.dotnet-build.outputs.security_build_attempt }}",
            "PRODUCER_ZIP_DIGEST": "${{ needs.dotnet-build.outputs.security_build_digest }}",
            "PRODUCER_SOURCE": "${{ needs.dotnet-build.outputs.security_build_source }}",
            "PRODUCER_SDK": "${{ needs.dotnet-build.outputs.security_build_sdk }}",
            "PRODUCER_PLATFORM": "${{ needs.dotnet-build.outputs.security_build_platform }}",
            "EVENT_HEAD": "${{ github.event.pull_request.head.sha || github.event.merge_group.head_sha }}",
            "AVMIG_REQUIRED": "${{ needs.dotnet-build.outputs.avmig_contract }}",
        }, metadata_step["env"])
        self.assertEqual({
            "PRODUCER_TAR_DIGEST": "${{ needs.dotnet-build.outputs.security_build_tar_digest }}",
            "PRODUCER_SOURCE": "${{ needs.dotnet-build.outputs.security_build_source }}",
        }, restore["env"])
        self.assertEqual("${{ needs.dotnet-build.outputs.security_build_id }}", download["with"]["artifact-ids"])
        self.assertEqual("error", download["with"]["digest-mismatch"])
        self.assertIn('python3 -B scripts/ci/pr_security_build_evidence.py metadata "$metadata"',
                      metadata_step["run"])
        self.assertEqual('python3 -B scripts/ci/pr_security_build_evidence.py restore "$RUNNER_TEMP/security-dotnet-build" "$RUNNER_TEMP/security-runtime-context"',
                         restore["run"])
        steps = jobs["security-scan"]["steps"]
        for step in (metadata_step, download, restore):
            self.assertEqual("needs.dotnet-build.outputs.security_compose == 'true'", step["if"])
            self.assertNotIn("continue-on-error", step)
        self.assertLess(steps.index(metadata_step), steps.index(download))
        self.assertLess(steps.index(download), steps.index(restore))
        for step in steps:
            if step not in (metadata_step, download, restore):
                self.assertNotRegex(json.dumps(step), r"needs\.dotnet-build\.outputs\.security_build_")


class FunctionalGateTests(WorkflowBashTests):
    @staticmethod
    def step() -> dict:
        return workflow_step(CI, "functional-fast", "Enforce selected Functional evidence or explicit exemption")

    @staticmethod
    def applicable() -> dict:
        return {"ROUTE_RESULT": "success", "REQUIRED": "true", "ROUTING_REASON": "runtime-or-unclassified-change",
                "RUNTIME_RESULT": "success", "FUNCTIONAL_RESULT": "success", "PR_HEAD_SHA": SHA}

    def test_success_and_only_the_documentation_exemption_pass(self) -> None:
        self.assert_exit(self.step(), self.applicable(), success=True)
        exempt = self.applicable() | {"REQUIRED": "false", "ROUTING_REASON": "validated-documentation-only",
                                     "RUNTIME_RESULT": "skipped", "FUNCTIONAL_RESULT": "skipped"}
        self.assert_exit(self.step(), exempt, success=True)
        for key, values in {
            "ROUTING_REASON": ("", "unknown-diff-run-all", "runtime-or-unclassified-change"),
            "RUNTIME_RESULT": ("success", "failure", "cancelled", ""),
            "FUNCTIONAL_RESULT": ("success", "failure", "cancelled", ""),
        }.items():
            for value in values:
                with self.subTest(key=key, value=value):
                    self.assert_exit(self.step(), exempt | {key: value}, success=False)

    def test_applicable_route_requires_both_successful_children_and_a_valid_router(self) -> None:
        for key in ("ROUTE_RESULT", "RUNTIME_RESULT", "FUNCTIONAL_RESULT"):
            for value in (*INVALID_STATES, None):
                with self.subTest(key=key, value=value):
                    self.assert_exit(self.step(), self.applicable() | {key: value}, success=False)
        for value in INVALID_FLAGS:
            with self.subTest(required=value):
                self.assert_exit(self.step(), self.applicable() | {"REQUIRED": value}, success=False)

    def test_actual_gate_bindings_and_registered_child_conditions_remain_strict(self) -> None:
        self.assertNotIn("if", self.step())
        self.assertNotIn("continue-on-error", self.step())
        self.assertEqual({
            "ROUTE_RESULT": "${{ needs.changes.result }}",
            "REQUIRED": "${{ needs.changes.outputs.functional }}",
            "ROUTING_REASON": "${{ needs.changes.outputs.functional_reason }}",
            "RUNTIME_RESULT": "${{ needs.functional-runtime.result }}",
            "FUNCTIONAL_RESULT": "${{ needs.functional-run.result }}",
            "PR_HEAD_SHA": "${{ github.event.pull_request.head.sha || github.event.merge_group.head_sha }}",
        }, self.step()["env"])
        for child in ("functional-runtime", "functional-run"):
            self.assertEqual("needs.changes.outputs.functional == 'true'", workflow_jobs(CI)[child]["if"])


class PerformanceGateTests(WorkflowBashTests):
    def setUp(self) -> None:
        super().setUp()
        self.link_performance_scripts()

    @staticmethod
    def step() -> dict:
        return workflow_step(PERFORMANCE, "gate", "Enforce policy and required child state")

    @staticmethod
    def suspended() -> dict:
        return {"ROUTING_RESULT": "success", "REQUIRED": "false", "APPLICABLE": "true",
                "ASSURANCE_MODE": "suspended", "BENCHMARK_RESULT": "skipped"}

    def test_applicable_and_inapplicable_routes_retain_explicit_suspension(self) -> None:
        for applicable in ("true", "false"):
            with self.subTest(applicable=applicable):
                self.assert_exit(self.step(), self.suspended() | {"APPLICABLE": applicable}, success=True)
                receipt = json.loads((self.work / "artifacts/performance/api-assurance/status.json").read_text())
                self.assertEqual("NOT_EVALUATED", receipt["numericalDecision"])
                self.assertFalse(receipt["numericalAcceptanceCredit"])
                self.assertFalse(receipt["baselineQualificationCredit"])

    def test_router_failure_unknown_flags_and_non_skipped_benchmark_cannot_pass(self) -> None:
        mutations = {
            "ROUTING_RESULT": (*INVALID_STATES, None),
            "REQUIRED": ("true", *INVALID_FLAGS),
            "APPLICABLE": INVALID_FLAGS,
            "ASSURANCE_MODE": ("active", "", "unknown", None),
            "BENCHMARK_RESULT": ("success", "failure", "cancelled", "", "unknown", None),
        }
        for key, values in mutations.items():
            for value in values:
                with self.subTest(key=key, value=value):
                    self.assert_exit(self.step(), self.suspended() | {key: value}, success=False)

    def test_actual_gate_bindings_and_benchmark_condition_remain_strict(self) -> None:
        self.assertNotIn("if", self.step())
        self.assertNotIn("continue-on-error", self.step())
        self.assertEqual({
            "ROUTING_RESULT": "${{ needs.route.result }}", "REQUIRED": "${{ needs.route.outputs.required }}",
            "APPLICABLE": "${{ needs.route.outputs.applicable }}", "ASSURANCE_MODE": "${{ needs.route.outputs.assurance_mode }}",
            "BENCHMARK_RESULT": "${{ needs.benchmark.result }}",
        }, self.step()["env"])
        self.assertEqual("needs.route.outputs.required == 'true'", workflow_jobs(PERFORMANCE)["benchmark"]["if"])


class PerformanceRoutingBoundaryTests(WorkflowBashTests):
    def setUp(self) -> None:
        super().setUp()
        self.base, self.first, self.head = self.group_history()
        self.link_performance_scripts()
        self.bin = self.work / "bin"
        self.bin.mkdir()
        wrapper = self.bin / "python3"
        # Governance has separate contract/history tests. All path routing and
        # policy calls delegate to the real CLI unless a harness fault is injected.
        wrapper.write_text(f"#!{sys.executable}\n" + '''import json, os, sys
from pathlib import Path
args = sys.argv[1:]
if args[:1] == ["scripts/performance/api_k6.py"]:
    with Path(os.environ["API_COMMANDS"]).open("a") as handle:
        handle.write(json.dumps(args) + "\\n")
    if args[1] == "governance":
        raise SystemExit(0)
    if args[1] == "harness-route" and "HARNESS_EXIT" in os.environ:
        print(os.environ.get("HARNESS_OUTPUT", ""))
        raise SystemExit(int(os.environ["HARNESS_EXIT"]))
os.execv(sys.executable, [sys.executable, *args])
''', encoding="utf-8")
        wrapper.chmod(0o755)

    @staticmethod
    def step() -> dict:
        return workflow_step(PERFORMANCE, "route", "Classify relevant changes")

    def inputs(self, event: str, base: str) -> dict:
        return {"EVENT_NAME": event, "PR_BASE_SHA": base if event == "pull_request" else "",
                "MERGE_GROUP_BASE_SHA": base if event == "merge_group" else "", "PUSH_BASE_SHA": "",
                "GITHUB_SHA": self.head, "HARNESS_EXIT": None,
                "HARNESS_OUTPUT": None, "API_COMMANDS": str(self.work / "commands.jsonl"),
                "PATH": str(self.bin) + os.pathsep + os.environ["PATH"]}

    def test_route_uses_the_real_event_provenance_inputs(self) -> None:
        self.assertEqual({
            "EVENT_NAME": "${{ github.event_name }}", "PR_BASE_SHA": "${{ github.event.pull_request.base.sha }}",
            "MERGE_GROUP_BASE_SHA": "${{ github.event.merge_group.base_sha }}", "PUSH_BASE_SHA": "${{ github.event.before }}",
        }, self.step()["env"])
        self.assertNotIn("if", self.step())
        self.assertNotIn("continue-on-error", self.step())

    def test_valid_pr_and_group_use_the_complete_base_range_and_real_suspension(self) -> None:
        for event in ("pull_request", "merge_group"):
            with self.subTest(event=event):
                (self.work / "outputs").write_text("")
                (self.work / "commands.jsonl").write_text("")
                self.assert_exit(self.step(), self.inputs(event, self.base), success=True)
                outputs = dict(line.split("=", 1) for line in (self.work / "outputs").read_text().splitlines())
                self.assertEqual("true", outputs["applicable"])
                self.assertEqual("false", outputs["required"])
                self.assertEqual("suspended", outputs["assurance_mode"])
                self.assertEqual('["fast"]', outputs["modes"])
                commands = [json.loads(line) for line in (self.work / "commands.jsonl").read_text().splitlines()]
                self.assertEqual(["governance", "route", "diagnostic-route", "harness-route"], [args[1] for args in commands])
                self.assertTrue(all(args[2:] == ["--base", self.base] for args in commands))

    def test_missing_zero_and_unavailable_bounds_cannot_emit_a_successful_route(self) -> None:
        for event in ("pull_request", "merge_group"):
            for base in ("", "0" * 40, "f" * 40):
                with self.subTest(event=event, base=base):
                    (self.work / "outputs").write_text("")
                    self.assert_exit(self.step(), self.inputs(event, base), success=False)
                    self.assertEqual("", (self.work / "outputs").read_text())

    def test_harness_failure_and_unknown_output_propagate_instead_of_selecting_fast_only(self) -> None:
        for exit_code, output in (("7", "false"), ("0", ""), ("0", "unknown"), ("0", "TRUE")):
            with self.subTest(exit_code=exit_code, output=output):
                self.assert_exit(self.step(), self.inputs("merge_group", self.base) |
                                 {"HARNESS_EXIT": exit_code, "HARNESS_OUTPUT": output}, success=False)
        self.assert_exit(self.step(), self.inputs("merge_group", self.base) |
                         {"HARNESS_EXIT": "0", "HARNESS_OUTPUT": "true"}, success=True)
        self.assertIn('modes=["fast","regression"]', (self.work / "outputs").read_text())


class PublicationScanBoundaryTests(WorkflowBashTests):
    def setUp(self) -> None:
        super().setUp()
        self.base, self.first, self.head = self.group_history()
        self.bin = self.work / "bin"
        self.bin.mkdir()
        docker = self.bin / "docker"
        docker.write_text(f"#!{sys.executable}\n" + '''import json, os, sys
from pathlib import Path
Path(os.environ["SCANNER_ARGUMENTS"]).write_text(json.dumps(sys.argv[1:]))
raise SystemExit(int(os.environ["SCANNER_EXIT"]))
''', encoding="utf-8")
        docker.chmod(0o755)

    def inputs(self, base: str) -> dict:
        return {"GITHUB_EVENT_NAME": "merge_group", "MERGE_GROUP_BASE_SHA": base,
                "PR_BASE_SHA": "", "PR_HEAD_SHA": "", "GITHUB_SHA": self.head,
                "SCANNER_EXIT": "0", "SCANNER_ARGUMENTS": str(self.work / "scanner.json"),
                "PATH": str(self.bin) + os.pathsep + os.environ["PATH"]}

    def scans(self):
        for workflow, job in ((PUBLICATION, "publication-readiness"), (CI, "security-scan")):
            yield workflow_step(workflow, job, "Scan PR diff or current ref history with Gitleaks")

    def test_both_scanners_cover_all_group_members_and_propagate_command_outcomes(self) -> None:
        self.assertEqual({self.first, self.head}, set(self.git("rev-list", f"{self.base}..{self.head}").splitlines()))
        for step in self.scans():
            for status in (0, 1, 127, 130):
                with self.subTest(report=step["run"].split("--report-path")[-1], status=status):
                    result = self.execute(step, self.inputs(self.base) | {"SCANNER_EXIT": str(status)})
                    self.assertEqual(status, result.returncode, result.stdout + result.stderr)
                    arguments = json.loads((self.work / "scanner.json").read_text())
                    self.assertIn(f"--log-opts={self.base}..{self.head}", arguments)

    def test_unknown_or_unrelated_queue_bounds_fail_before_the_scanner(self) -> None:
        self.git("checkout", "-q", "--orphan", "unrelated")
        self.git("rm", "-rfq", "--", ".")
        unrelated = self.commit_file("other.md", "Unrelated root\n")
        self.git("checkout", "-q", "main")
        for step in self.scans():
            for base in ("", "0" * 40, "f" * 40, unrelated):
                with self.subTest(base=base):
                    (self.work / "scanner.json").unlink(missing_ok=True)
                    self.assert_exit(step, self.inputs(base), success=False)
                    self.assertFalse((self.work / "scanner.json").exists())

    def test_pr_and_current_ref_scans_keep_their_own_revision_bounds(self) -> None:
        for step in self.scans():
            with self.subTest(event="pull_request"):
                self.assert_exit(step, self.inputs(self.base) | {
                    "GITHUB_EVENT_NAME": "pull_request", "PR_BASE_SHA": self.base, "PR_HEAD_SHA": self.first,
                }, success=True)
                arguments = json.loads((self.work / "scanner.json").read_text())
                self.assertIn(f"--log-opts={self.base}..{self.first}", arguments)
            for event in ("push", "workflow_dispatch"):
                with self.subTest(event=event):
                    self.assert_exit(step, self.inputs(self.base) | {"GITHUB_EVENT_NAME": event}, success=True)
                    arguments = json.loads((self.work / "scanner.json").read_text())
                    self.assertIn(f"--log-opts={self.head}", arguments)

    def test_missing_pr_provenance_fails_before_the_scanner(self) -> None:
        for step in self.scans():
            for missing in ("PR_BASE_SHA", "PR_HEAD_SHA"):
                with self.subTest(missing=missing):
                    (self.work / "scanner.json").unlink(missing_ok=True)
                    values = self.inputs(self.base) | {
                        "GITHUB_EVENT_NAME": "pull_request", "PR_BASE_SHA": self.base, "PR_HEAD_SHA": self.first,
                    }
                    values[missing] = ""
                    self.assert_exit(step, values, success=False)
                    self.assertFalse((self.work / "scanner.json").exists())

    def test_publication_has_no_routing_exemption_or_failure_mask_on_validation_steps(self) -> None:
        job = workflow_jobs(PUBLICATION)["publication-readiness"]
        self.assertNotIn("if", job)
        self.assertNotIn("needs", job)
        for step in job["steps"]:
            if "run" in step:
                self.assertNotIn("if", step)
                self.assertNotIn("continue-on-error", step)
        for step in self.scans():
            self.assertEqual({
                "PR_BASE_SHA": "${{ github.event.pull_request.base.sha }}",
                "PR_HEAD_SHA": "${{ github.event.pull_request.head.sha }}",
                "MERGE_GROUP_BASE_SHA": "${{ github.event.merge_group.base_sha }}",
            }, step["env"])
            self.assertNotIn("if", step)
            self.assertNotIn("continue-on-error", step)


class RequiredContextContractTests(unittest.TestCase):
    def test_all_six_registered_contexts_keep_unconditional_gates_and_dependency_topology(self) -> None:
        self.assertEqual([], contract.repository_errors())
        registry = contract.load_required_check_registry()
        self.assertEqual(6, len(registry["checks"]))
        for item in registry["checks"]:
            with self.subTest(context=item["context"]):
                job = workflow_jobs(item["workflow"])[item["job"]]
                self.assertEqual(item["context"], job["name"])
                self.assertNotIn("continue-on-error", job)
                if item["prerequisites"]:
                    self.assertIn(job.get("if"), ("always()", "${{ always() }}"))

    def test_ci_router_uses_event_base_and_whole_group_head(self) -> None:
        step = workflow_step(CI, "changes", "Route changed files once")
        self.assertEqual({
            "BASE_SHA": "${{ github.event.pull_request.base.sha || github.event.merge_group.base_sha }}",
            "HEAD_SHA": "${{ github.event.pull_request.head.sha || github.event.merge_group.head_sha }}",
        }, step["env"])
        self.assertEqual("bash scripts/ci/route-main-ci-changes.sh", step["run"])

    def test_each_context_rejects_failed_cancelled_skipped_missing_and_unknown_check_evidence(self) -> None:
        registry = contract.load_required_check_registry()
        now = dt.datetime(2026, 12, 1, 12, tzinfo=dt.timezone.utc)
        checks = [{
            "id": index + 1, "name": item["context"], "head_sha": SHA, "status": "completed",
            "conclusion": "success", "completed_at": "2026-12-01T11:59:00Z",
            "app": {"id": item["producer"]["integration_id"], "slug": item["producer"]["app_slug"]},
            "workflow": item["workflow"], "workflow_event": "pull_request", "workflow_head_sha": SHA,
        } for index, item in enumerate(registry["checks"])]
        self.assertEqual("pass", contract.exact_head_report(registry, SHA, checks, [], now=now)["decision"])
        for index, item in enumerate(registry["checks"]):
            for conclusion in ("failure", "cancelled", "skipped", "unknown", None, "missing"):
                with self.subTest(context=item["context"], conclusion=conclusion):
                    candidate = copy.deepcopy(checks)
                    if conclusion == "missing":
                        candidate.pop(index)
                    else:
                        candidate[index]["conclusion"] = conclusion
                    report = contract.exact_head_report(registry, SHA, candidate, [], now=now)
                    self.assertEqual("fail", report["decision"])


if __name__ == "__main__":
    unittest.main()
