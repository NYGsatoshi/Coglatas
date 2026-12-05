#!/usr/bin/env python3
"""Exercise real lane orchestration with synthetic leaf commands; not scanner proof."""
from __future__ import annotations

import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
STAGES = {
    "core": ["prepare", "sec03", "sec05", "aud02", "cleanup"],
    "schemathesis": ["prepare", "sec03", "sec04", "cleanup"],
    "zap": ["prepare", "sec03", "sec06", "cleanup"],
}
SHA = "a" * 40


class RuntimePhaseProfileTests(unittest.TestCase):
    def execute(self, *, event="pull_request", failure="", overrides=None):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            scripts = root / "scripts/ci"
            scripts.mkdir(parents=True)
            for name in ("parallel-lane-lib.sh", "run-security-runtime-parallel.sh"):
                (scripts / name).write_bytes((ROOT / "scripts/ci" / name).read_bytes())
            (scripts / "run-security-runtime-smoke.sh").write_text(
                '#!/usr/bin/env bash\n'
                'set -eu\n'
                'lane="${COGLATAS_SECURITY_CI_PROJECT##*-}"\n'
                'printf "%s %s\\n" "$1" "${COGLATAS_SECURITY_RUNTIME_FAILED:-unset}" >> "$TRACE/$lane"\n'
                'if [[ "$lane:$1" == "$FAIL_STAGE" ]]; then exit 23; fi\n',
                encoding="utf-8",
            )
            trace = root / "trace"
            trace.mkdir()
            environment = os.environ.copy()
            environment.pop("COGLATAS_SECURITY_RUNTIME_FAILED", None)
            environment.update({
                "RUNNER_TEMP": temporary,
                "CI_PARALLEL_LOG_DIR": str(root / "logs"),
                "COGLATAS_SECURITY_CI_PASSWORD": "synthetic-profile-fixture",
                "GITHUB_ACTIONS": "true", "GITHUB_EVENT_NAME": event,
                "GITHUB_JOB": "security-scan", "GITHUB_SHA": SHA,
                "GITHUB_RUN_ID": "42", "GITHUB_RUN_ATTEMPT": "2",
                "TRACE": str(trace), "FAIL_STAGE": failure,
            })
            environment.update(overrides or {})
            result = subprocess.run(
                ["bash", "scripts/ci/run-security-runtime-parallel.sh"], cwd=root,
                env=environment, text=True, capture_output=True, timeout=20, check=False,
            )
            traces = {lane: (trace / lane).read_text(encoding="utf-8").splitlines() for lane in STAGES}
            rows = []
            for line in result.stdout.splitlines():
                if line.startswith("MQ06_SECURITY_PHASE_PROFILE "):
                    pairs = [part.split("=", 1) for part in line.split()[1:]]
                    record = dict(pairs)
                    self.assertEqual(len(pairs), len(record))
                    self.assertEqual(set(record), {
                        "v", "sha", "run", "attempt", "job", "lane", "stage", "start_ms", "end_ms", "exit",
                    })
                    self.assertEqual([record[key] for key in ("v", "sha", "run", "attempt", "job")],
                                     ["1", SHA, "42", "2", "security-scan"])
                    self.assertGreaterEqual(int(record["start_ms"]), 0)
                    self.assertLessEqual(int(record["start_ms"]), int(record["end_ms"]))
                    self.assertLessEqual(int(record["end_ms"]), 5400000)
                    rows.append(record)
            self.assertNotIn("MQ06_SECURITY_PHASE_PROFILE_INCOMPLETE", result.stdout)
            self.assertNotIn("synthetic-profile-fixture", result.stdout + result.stderr)
            return result, traces, rows

    def assert_inventory(self, traces, rows, failure=""):
        for lane, phases in STAGES.items():
            expected = list(phases)
            failed = failure.startswith(lane + ":") and failure != lane + ":cleanup"
            if failed:
                stage = failure.split(":", 1)[1]
                expected = expected[:expected.index(stage) + 1] + ["cleanup"]
            self.assertEqual(traces[lane], [
                phase + " " + (str(failed).lower() if phase == "cleanup" else "unset")
                for phase in expected
            ])
            actual = [row for row in rows if row["lane"] == lane]
            self.assertEqual([row["stage"] for row in actual], expected)
            self.assertEqual([int(row["exit"]) for row in actual], [
                23 if failure == lane + ":" + phase else 0 for phase in expected
            ])
            for previous, current in zip(actual, actual[1:]):
                self.assertLessEqual(int(previous["end_ms"]), int(current["start_ms"]))

    def test_hosted_pr_and_merge_group_record_all_thirteen_stages(self):
        for event in ("pull_request", "merge_group"):
            with self.subTest(event=event):
                result, traces, rows = self.execute(event=event)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(len(rows), 13)
                self.assert_inventory(traces, rows)
                self.assertIn("All selected parallel CI lanes passed.", result.stdout)

    def test_stage_failures_propagate_and_cleanup_still_runs(self):
        for failure in ("core:prepare", "core:sec03", "core:sec05", "core:aud02",
                        "schemathesis:sec04", "zap:sec06"):
            with self.subTest(failure=failure):
                result, traces, rows = self.execute(failure=failure)
                self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
                self.assert_inventory(traces, rows, failure)
                self.assertIn("One or more parallel CI lanes failed.", result.stdout)
                self.assertIn("security-" + failure.split(":")[0] + " (exit 23)", result.stdout)

    def test_existing_cleanup_failure_policy_is_not_changed(self):
        result, traces, rows = self.execute(failure="zap:cleanup")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assert_inventory(traces, rows, "zap:cleanup")
        self.assertEqual(len(rows), 13)

    def test_nonhosted_or_ineligible_contexts_keep_original_execution(self):
        for overrides in ({"GITHUB_ACTIONS": "false"}, {"GITHUB_EVENT_NAME": "push"},
                          {"GITHUB_JOB": "other"}, {"GITHUB_SHA": "invalid"},
                          {"GITHUB_RUN_ID": "0"}, {"GITHUB_RUN_ATTEMPT": ""}):
            with self.subTest(overrides=overrides):
                result, traces, rows = self.execute(overrides=overrides)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(rows, [])
                self.assertNotIn("MQ06_SECURITY_PHASE_PROFILE", result.stdout)
                for lane, phases in STAGES.items():
                    self.assertEqual(traces[lane], [phase + (" false" if phase == "cleanup" else " unset")
                                                    for phase in phases])


if __name__ == "__main__":
    unittest.main()
