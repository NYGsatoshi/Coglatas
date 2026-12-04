#!/usr/bin/env python3
from __future__ import annotations

import hashlib
import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from main_frontend_transfer import select, verify
from required_check_contract import _jobs


MODULE = Path(__file__).with_name("validate-main-check-results.py")
SPEC = importlib.util.spec_from_file_location("main_check_results", MODULE)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError("Unable to load the Main check result guard")
guard = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(guard)
SHA = "a" * 40


def execution():
    return {"GITHUB_EVENT_NAME": "push", "GITHUB_REF": "refs/heads/main",
            "GITHUB_REPOSITORY_ID": "1261244608", "GITHUB_REPOSITORY": "Coglatate/Coglatas", "GITHUB_SHA": SHA,
            "GITHUB_WORKFLOW_REF": "Coglatate/Coglatas/.github/workflows/main-build-artifacts.yml@refs/heads/main",
            "GITHUB_RUN_ID": "42", "GITHUB_RUN_ATTEMPT": "1"}


def needs(context):
    return {name: {"result": "success", "outputs": {"ignored": "sensitive output"}}
            for name in guard.PREREQUISITES[context]}


class MainCheckResultTests(unittest.TestCase):
    def test_structural_failure_and_missing_dependency_block_main_build(self):
        candidate = needs("build-test")
        self.assertIn("performance-db", candidate)
        for result in ("failure", "skipped", "cancelled"):
            candidate["performance-db"]["result"] = result
            with self.subTest(result=result), self.assertRaises(ValueError):
                guard.validate_main_results("build-test", candidate, execution())
        del candidate["performance-db"]
        with self.assertRaises(ValueError):
            guard.validate_main_results("build-test", candidate, execution())

    def test_actual_success_preserves_exact_execution_and_only_safe_results(self):
        for context in guard.PREREQUISITES:
            with self.subTest(context=context):
                identity = guard.validate_main_results(context, needs(context), execution())
                self.assertEqual(SHA, identity["sourceSha"])
                self.assertEqual(42, identity["workflowRunId"])
                self.assertEqual(1, identity["workflowRunAttempt"])
                self.assertEqual("PASS", identity["decision"])
                self.assertEqual(set(guard.PREREQUISITES[context]), set(identity["prerequisiteResults"]))
                self.assertNotIn("sensitive output", json.dumps(identity))

    def test_every_failed_cancelled_skipped_pending_missing_or_unknown_result_rejects(self):
        for context in guard.PREREQUISITES:
            for job in guard.PREREQUISITES[context]:
                for result in ("failure", "cancelled", "skipped", "neutral", "timed_out",
                               "pending", "in_progress", "success ", "unknown", None, True):
                    candidate = needs(context)
                    candidate[job]["result"] = result
                    with self.subTest(context=context, job=job, result=result), self.assertRaises(ValueError):
                        guard.validate_main_results(context, candidate, execution())
                for item in ({}, None, "success"):
                    candidate = needs(context)
                    candidate[job] = item
                    with self.subTest(context=context, job=job, item=item), self.assertRaises(ValueError):
                        guard.validate_main_results(context, candidate, execution())

    def test_successful_producer_without_real_validation_cannot_pass(self):
        for context in ("build-test", "frontend-test", "security-scan"):
            candidate = needs(context)
            del candidate["main-validation"]
            with self.subTest(context=context), self.assertRaises(ValueError):
                guard.validate_main_results(context, candidate, execution())
        candidate = needs("functional-fast")
        del candidate["functional-fast-domains"]
        with self.assertRaises(ValueError):
            guard.validate_main_results("functional-fast", candidate, execution())

    def test_dependency_substitution_extra_jobs_and_non_object_inputs_reject(self):
        for context in guard.PREREQUISITES:
            candidate = needs(context)
            candidate.pop(next(iter(candidate)))
            candidate["unrelated-green-job"] = {"result": "success"}
            for item in (candidate, needs(context) | {"extra": {"result": "success"}}, [], None):
                with self.subTest(context=context, item=item), self.assertRaises(ValueError):
                    guard.validate_main_results(context, item, execution())
        with self.assertRaises(ValueError):
            guard.validate_main_results("functional-full", {}, execution())

    def test_each_execution_records_the_actual_workflow_attempt(self):
        for attempt in ("1", "2", "19"):
            with self.subTest(attempt=attempt):
                identity = guard.validate_main_results("build-test", needs("build-test"),
                                                       execution() | {"GITHUB_RUN_ATTEMPT": attempt})
                self.assertEqual(int(attempt), identity["workflowRunAttempt"])
                self.assertEqual(42, identity["workflowRunId"])
                self.assertEqual(SHA, identity["sourceSha"])

    def test_foreign_pr_manual_non_main_stale_workflow_and_invalid_execution_rejects(self):
        changes = ({"GITHUB_EVENT_NAME": "pull_request"}, {"GITHUB_EVENT_NAME": "workflow_dispatch"},
                   {"GITHUB_REF": "refs/heads/other"}, {"GITHUB_REPOSITORY": "fork/Coglatas"},
                   {"GITHUB_REPOSITORY_ID": "42"}, {"GITHUB_REPOSITORY_ID": ""},
                   {"GITHUB_WORKFLOW_REF": "Coglatate/Coglatas/.github/workflows/ci.yml@refs/heads/main"},
                   {"GITHUB_SHA": "a" * 7}, {"GITHUB_SHA": "$(unsafe)"}, {"GITHUB_RUN_ID": "0"},
                   {"GITHUB_RUN_ID": "missing"}, {"GITHUB_RUN_ATTEMPT": "0"}, {"GITHUB_RUN_ATTEMPT": ""},
                   {"GITHUB_RUN_ATTEMPT": "missing"}, {"GITHUB_RUN_ATTEMPT": "01"})
        for change in changes:
            with self.subTest(change=change), self.assertRaises(ValueError):
                guard.validate_main_results("build-test", needs("build-test"), execution() | change)
        missing = execution()
        del missing["GITHUB_RUN_ATTEMPT"]
        with self.assertRaises(ValueError):
            guard.validate_main_results("build-test", needs("build-test"), missing)

    def test_cli_returns_nonzero_for_missing_malformed_and_failed_evidence_without_echoing_outputs(self):
        for raw in ("not JSON", "null", json.dumps(needs("build-test") | {"main-validation": {"result": "failure"}})):
            result = subprocess.run([sys.executable, str(MODULE)],
                                    env=execution() | {"CHECK_CONTEXT": "build-test", "NEEDS_JSON": raw},
                                    capture_output=True, text=True, check=False)
            with self.subTest(raw=raw):
                self.assertNotEqual(0, result.returncode)
                self.assertNotIn("sensitive output", result.stdout + result.stderr)
                self.assertNotIn('"decision": "PASS"', result.stdout)

    def test_cli_records_attempt_two_in_identity_and_safe_summary(self):
        with tempfile.TemporaryDirectory() as temporary:
            summary = Path(temporary) / "summary.md"
            result = subprocess.run([sys.executable, str(MODULE)],
                                    env=execution() | {"CHECK_CONTEXT": "build-test",
                                                       "NEEDS_JSON": json.dumps(needs("build-test")),
                                                       "GITHUB_RUN_ATTEMPT": "2", "GITHUB_STEP_SUMMARY": str(summary)},
                                    capture_output=True, text=True, check=False)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(2, json.loads(result.stdout)["workflowRunAttempt"])
            text = summary.read_text(encoding="utf-8")
            self.assertIn(f"Exact SHA `{SHA}`, run 42, attempt 2.", text)
            self.assertNotIn("sensitive output", result.stdout + text)



class MainFrontendTransferTests(unittest.TestCase):
    def producer(self):
        return execution() | {
            "FRONTEND_PRODUCER_ARTIFACT_ID": "123",
            "FRONTEND_PRODUCER_ARCHIVE_SHA256": "b" * 64,
            "FRONTEND_PRODUCER_SOURCE_SHA": SHA,
            "FRONTEND_PRODUCER_RUN_ID": "42",
            "FRONTEND_PRODUCER_ATTEMPT": "1",
        }

    def test_first_attempt_selects_exact_producer(self):
        self.assertEqual(select(self.producer()), {
            "mode": "producer", "artifact_id": "123", "archive_sha256": "b" * 64,
        })

    def test_reruns_retain_combined_artifact_even_when_old_producer_has_expired(self):
        for attempt in ("2", "19"):
            with self.subTest(attempt=attempt):
                self.assertEqual(select(execution() | {"GITHUB_RUN_ATTEMPT": attempt}),
                                 {"mode": "combined"})

    def test_wrong_or_missing_first_attempt_producer_cannot_fall_back(self):
        for field, bad in (
            ("FRONTEND_PRODUCER_ARTIFACT_ID", "0"),
            ("FRONTEND_PRODUCER_ARTIFACT_ID", "1,2"),
            ("FRONTEND_PRODUCER_ARTIFACT_ID", "123\nmode=combined"),
            ("FRONTEND_PRODUCER_ARCHIVE_SHA256", "b" * 63),
            ("FRONTEND_PRODUCER_SOURCE_SHA", "c" * 40),
            ("FRONTEND_PRODUCER_RUN_ID", "43"),
            ("FRONTEND_PRODUCER_ATTEMPT", "2"),
        ):
            with self.subTest(field=field, bad=bad), self.assertRaises(ValueError):
                select(self.producer() | {field: bad})
            missing = self.producer()
            del missing[field]
            with self.subTest(missing=field), self.assertRaises(ValueError):
                select(missing)

    def test_untrusted_execution_cannot_select_either_path(self):
        for change in (
            {"GITHUB_EVENT_NAME": "pull_request"},
            {"GITHUB_EVENT_NAME": "merge_group"},
            {"GITHUB_EVENT_NAME": "workflow_dispatch"},
            {"GITHUB_REF": "refs/heads/topic"},
            {"GITHUB_REPOSITORY_ID": "1"},
            {"GITHUB_WORKFLOW_REF": "Coglatate/Coglatas/.github/workflows/ci.yml@refs/heads/main"},
            {"GITHUB_SHA": "a" * 7},
            {"GITHUB_RUN_ID": "0"},
            {"GITHUB_RUN_ATTEMPT": "01"},
        ):
            for attempt in ("1", "2"):
                with self.subTest(change=change, attempt=attempt), self.assertRaises(ValueError):
                    select(self.producer() | {"GITHUB_RUN_ATTEMPT": attempt} | change)

    def test_archive_digest_accepts_exact_bytes_and_rejects_missing_corrupt_or_symlink(self):
        with tempfile.TemporaryDirectory() as temporary:
            archive = Path(temporary) / "frontend.tar"
            content = b"synthetic frontend archive"
            digest = hashlib.sha256(content).hexdigest()
            with self.assertRaises(ValueError):
                verify(archive, digest)
            archive.write_bytes(content)
            verify(archive, digest)
            with self.assertRaises(ValueError):
                verify(archive, "")
            archive.write_bytes(content + b"corrupt")
            with self.assertRaises(ValueError):
                verify(archive, digest)
            archive.write_bytes(content)
            alias = Path(temporary) / "alias.tar"
            alias.symlink_to(archive)
            with self.assertRaises(ValueError):
                verify(alias, digest)

    def test_cli_selection_and_rejection_do_not_publish_partial_outputs(self):
        entrypoint = MODULE.with_name("main_frontend_transfer.py")
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary) / "output"
            environment = self.producer() | {"GITHUB_OUTPUT": str(output)}
            result = subprocess.run([sys.executable, "-B", str(entrypoint), "select"],
                                    env=environment, capture_output=True, text=True, check=False)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn("mode=producer\nartifact_id=123\n", output.read_text(encoding="utf-8"))
            output.unlink()
            result = subprocess.run([sys.executable, "-B", str(entrypoint), "select"],
                                    env=environment | {"FRONTEND_PRODUCER_ATTEMPT": "2"},
                                    capture_output=True, text=True, check=False)
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse(output.exists())

    def test_actual_workflow_keeps_combined_dependency_and_full_frontend_gate(self):
        root = MODULE.parents[2] / ".github" / "workflows"
        hub = _jobs((root / "main-build-artifacts.yml").read_text(encoding="utf-8"))
        jobs = _jobs((root / "main-validation.yml").read_text(encoding="utf-8"))
        call = hub["main-validation"]
        self.assertEqual(set(call["needs"]), {"main-build-artifacts", "main-frontend-build"})
        self.assertNotIn("if", call)
        self.assertEqual(call["uses"], "./.github/workflows/main-validation.yml")
        for field in ("artifact_id", "archive_sha256", "source_sha", "run_id", "attempt"):
            self.assertEqual(call["with"]["frontend_" + field],
                             "${{ needs.main-frontend-build.outputs." + field + " }}")
        producer = hub["main-frontend-build"]
        self.assertEqual(producer["outputs"]["artifact_id"], "${{ steps.publish-frontend.outputs.artifact-id }}")
        steps = jobs["main-frontend-test"]["steps"]
        by_name = {step.get("name"): step for step in steps}
        narrow = by_name["Download exact same-run frontend producer artifact"]
        combined = by_name["Download main build artifacts"]
        verify_step = by_name["Verify frontend producer archive before restore"]
        selector = by_name["Select trusted Main frontend artifact"]
        self.assertEqual(selector["id"], "frontend-transfer")
        self.assertNotIn("if", selector)
        for step in (selector, narrow, combined, verify_step):
            self.assertNotIn("continue-on-error", step)
        self.assertEqual(narrow["if"], "steps.frontend-transfer.outputs.mode == 'producer'")
        self.assertEqual(combined["if"], "steps.frontend-transfer.outputs.mode == 'combined'")
        self.assertEqual(verify_step["if"], narrow["if"])
        self.assertEqual(narrow["with"]["artifact-ids"], "${{ steps.frontend-transfer.outputs.artifact_id }}")
        self.assertEqual(narrow["with"]["digest-mismatch"], "error")
        self.assertEqual(combined["with"]["name"], "main-build-artifacts")
        for forbidden in ("github-token", "repository", "run-id"):
            self.assertNotIn(forbidden, narrow["with"])
        restore = by_name["Restore prebuilt frontend outputs"]
        full = by_name["Run full frontend validation without rebuilding"]
        self.assertNotIn("if", restore)
        self.assertNotIn("if", full)
        self.assertNotIn("continue-on-error", full)
        self.assertLess(steps.index(selector), steps.index(narrow))
        self.assertLess(steps.index(narrow), steps.index(verify_step))
        self.assertLess(steps.index(verify_step), steps.index(restore))
        self.assertLess(steps.index(combined), steps.index(restore))
        self.assertLess(steps.index(restore), steps.index(full))
        self.assertEqual(full["run"], "bash scripts/ci/run-frontend-parallel.sh")
        for flag in ("FRONTEND_UNIT", "FRONTEND_ARCHITECTURE", "FRONTEND_LICENSE_GUARD", "FRONTEND_PLAYWRIGHT"):
            self.assertEqual(full["env"][flag], "true")
        self.assertIn("Verify redistributed Storybook output", by_name)
        self.assertEqual(set(hub["frontend-test"]["needs"]), guard.PREREQUISITES["frontend-test"])


if __name__ == "__main__":
    unittest.main()
