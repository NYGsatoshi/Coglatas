#!/usr/bin/env python3
"""Real-process timing controls using synthetic Git/run metadata, never CI proof."""

from datetime import datetime
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


SOURCE = Path(__file__).resolve().parent
FLAGS = ("FRONTEND_BUILD", "FRONTEND_UNIT", "FRONTEND_ARCHITECTURE",
         "FRONTEND_LICENSE_GUARD", "FRONTEND_STORYBOOK", "FRONTEND_PLAYWRIGHT")


class FrontendLaneEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="coglatas-lane-test-")
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        scripts = self.root / "scripts/ci"
        scripts.mkdir(parents=True)
        for name in ("parallel-lane-lib.sh", "run-frontend-parallel.sh", "frontend_lane_evidence.py"):
            shutil.copyfile(SOURCE / name, scripts / name)
        self.git("init", "-q")
        self.git("add", "scripts")
        self.git("-c", "user.name=Synthetic Fixture", "-c", "user.email=fixture@example.invalid",
                 "commit", "-qm", "Synthetic timing fixture")
        self.output = self.root / "artifacts/frontend-execution/lanes.json"
        self.environment = os.environ.copy()
        self.environment.update({flag: "false" for flag in FLAGS})
        self.environment.update({
            "GITHUB_SHA": self.git("rev-parse", "HEAD").stdout.strip(),
            "GITHUB_RUN_ID": "900001", "GITHUB_RUN_ATTEMPT": "2", "GITHUB_JOB": "frontend-test",
            "COGLATAS_FRONTEND_EXECUTION_EVIDENCE": "1",
            "RUNNER_TEMP": str(self.root / "temp"),
            "CI_PARALLEL_LOG_DIR": str(self.root / "temp/logs"),
        })
        (self.root / "temp").mkdir()

    def git(self, *args):
        return subprocess.run(["git", *args], cwd=self.root, text=True, capture_output=True, check=True)

    def run_command(self, args, *, environment=None):
        return subprocess.run(args, cwd=self.root, env=environment or self.environment,
                              text=True, capture_output=True, timeout=15)

    def run_library(self, body, *, flags=("FRONTEND_UNIT",), evidence=True):
        self.environment.update({flag: "true" for flag in flags})
        prefix = "source scripts/ci/parallel-lane-lib.sh\n"
        if evidence:
            prefix += "ci_parallel_enable_evidence\ntrap ci_parallel_cleanup_evidence EXIT\n"
        return self.run_command(["bash", "-c", prefix + body])

    def receipt(self):
        return json.loads(self.output.read_text())

    def validate(self, *, environment=None):
        return self.run_command(["python3", "-B", "scripts/ci/frontend_lane_evidence.py",
                                 "validate", str(self.output), "--json"], environment=environment)

    def successful_lane(self):
        result = self.run_library("ci_parallel_start frontend-unit true\nci_parallel_wait\n")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        return self.receipt()

    def mock_npm(self):
        directory = self.root / "bin"
        directory.mkdir()
        program = directory / "npm"
        program.write_text("#!/usr/bin/env bash\nprintf '%s\\n' \"$*\" >> npm-commands.txt\n")
        program.chmod(0o755)
        self.environment["PATH"] = str(directory) + os.pathsep + self.environment["PATH"]

    def test_frontend_entrypoint_records_exact_selection_without_changing_commands(self):
        self.mock_npm()
        self.environment.update({flag: "true" for flag in FLAGS})
        result = self.run_command(["bash", "scripts/ci/run-frontend-parallel.sh"])
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        receipt = self.receipt()
        self.assertEqual(receipt["selectedLanes"], ["frontend-build", "frontend-unit", "frontend-static",
                                                   "frontend-storybook", "frontend-playwright"])
        self.assertEqual(receipt["runId"], "900001")
        self.assertEqual(receipt["runAttempt"], 2)
        self.assertEqual(receipt["jobKey"], "frontend-test")
        self.assertEqual(sorted((self.root / "npm-commands.txt").read_text().splitlines()), sorted([
            "--prefix frontend run build", "--prefix frontend test",
            "--prefix frontend run check:architecture", "--prefix frontend run test:architecture",
            "--prefix frontend run test:syncfusion-license", "--prefix frontend run build-storybook",
            "run test:ui:angular:docker",
        ]))
        checked = self.validate()
        self.assertEqual(checked.returncode, 0, checked.stderr)
        self.assertEqual(json.loads(checked.stdout), receipt)
        self.assertFalse(list((self.root / "temp").glob("coglatas-frontend-lanes.*")))

    def test_explicit_all_false_selection_has_a_valid_empty_receipt(self):
        result = self.run_command(["bash", "scripts/ci/run-frontend-parallel.sh"])
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(self.receipt()["selectedLanes"], [])
        self.assertEqual(self.receipt()["lanes"], [])
        self.assertEqual(self.validate().returncode, 0)

    def test_missing_or_malformed_flag_is_not_an_empty_exemption(self):
        for value in (None, "", "TRUE", "false\n"):
            with self.subTest(value=value):
                environment = self.environment.copy()
                if value is None:
                    del environment["FRONTEND_UNIT"]
                else:
                    environment["FRONTEND_UNIT"] = value
                result = self.run_command(["bash", "scripts/ci/run-frontend-parallel.sh"], environment=environment)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(self.output.exists())

    def test_default_frontend_entrypoint_needs_no_evidence_metadata(self):
        self.mock_npm()
        environment = {key: value for key, value in self.environment.items()
                       if not key.startswith("GITHUB_") and key not in FLAGS}
        environment["COGLATAS_FRONTEND_EXECUTION_EVIDENCE"] = "0"
        environment["FRONTEND_UNIT"] = "true"
        result = self.run_command(["bash", "scripts/ci/run-frontend-parallel.sh"], environment=environment)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual((self.root / "npm-commands.txt").read_text(), "--prefix frontend test\n")
        self.assertFalse(self.output.exists())

    def test_default_caller_preserves_its_own_cleanup_and_failure_path(self):
        result = self.run_library("""
lane() { trap 'printf cleaned > cleanup.txt' EXIT; return 17; }
ci_parallel_start security-synthetic lane
ci_parallel_wait
""", flags=(), evidence=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("security-synthetic (exit 17)", result.stdout)
        self.assertEqual((self.root / "cleanup.txt").read_text(), "cleaned")
        self.assertFalse((self.root / "artifacts").exists())

    def test_children_overlap_and_short_completion_does_not_wait_for_first_pid(self):
        result = self.run_library("""
slow() { touch slow.ready; while [[ ! -f fast.ready ]]; do sleep 0.01; done; sleep 0.4; }
fast() { touch fast.ready; while [[ ! -f slow.ready ]]; do sleep 0.01; done; sleep 0.03; }
ci_parallel_start frontend-unit slow
ci_parallel_start frontend-playwright fast
ci_parallel_wait
""", flags=("FRONTEND_UNIT", "FRONTEND_PLAYWRIGHT"))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        slow, fast = self.receipt()["lanes"]
        at = lambda row, key: datetime.fromisoformat(row[key].replace("Z", "+00:00"))
        self.assertLess(at(slow, "startedAtUtc"), at(fast, "completedAtUtc"))
        self.assertLess(at(fast, "startedAtUtc"), at(slow, "completedAtUtc"))
        self.assertGreater((at(slow, "completedAtUtc") - at(fast, "completedAtUtc")).total_seconds(), 0.2)
        self.assertGreaterEqual(slow["durationMs"], 400)

    def test_child_exit_cleanup_is_inside_its_measured_interval(self):
        result = self.run_library("""
lane() { trap 'sleep 0.2; printf cleaned > cleanup.txt' EXIT; sleep 0.02; }
ci_parallel_start frontend-unit lane
ci_parallel_wait
""")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual((self.root / "cleanup.txt").read_text(), "cleaned")
        self.assertGreaterEqual(self.receipt()["lanes"][0]["durationMs"], 220)

    def test_failed_lane_retains_status_and_other_selected_lane_is_waited(self):
        result = self.run_library("""
bad() { return 7; }
good() { sleep 0.05; printf done > good.txt; }
ci_parallel_start frontend-unit bad
ci_parallel_start frontend-playwright good
ci_parallel_wait
""", flags=("FRONTEND_UNIT", "FRONTEND_PLAYWRIGHT"))
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((self.root / "good.txt").read_text(), "done")
        self.assertEqual([row["exitCode"] for row in self.receipt()["lanes"]], [7, 0])
        self.assertEqual(self.validate().returncode, 0)

    def test_timing_supervision_does_not_disable_command_errexit(self):
        result = self.run_library("""
lane() { false; printf incorrectly-continued > after-failure.txt; }
ci_parallel_start frontend-unit lane
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse((self.root / "after-failure.txt").exists())
        self.assertEqual(self.receipt()["lanes"][0]["exitCode"], 1)

    def test_signal_terminated_command_is_a_failed_lane(self):
        result = self.run_library("""
lane() { kill -TERM "$BASHPID"; }
ci_parallel_start frontend-unit lane
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.receipt()["lanes"][0]["exitCode"], 143)

    def test_supervisor_forwards_termination_and_waits_for_command_cleanup(self):
        result = self.run_library("""
lane() {
  trap 'sleep 0.1; printf cleaned > cleanup.txt' EXIT
  trap 'exit 143' TERM
  touch child.ready
  while true; do sleep 0.02; done
}
ci_parallel_start frontend-unit lane
while [[ ! -f child.ready ]]; do sleep 0.01; done
kill -TERM "${CI_PARALLEL_PIDS[0]}"
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((self.root / "cleanup.txt").read_text(), "cleaned")
        self.assertEqual(self.receipt()["lanes"][0]["exitCode"], 143)
        self.assertGreaterEqual(self.receipt()["lanes"][0]["durationMs"], 100)
        self.assertTrue((self.root / "temp/logs/frontend-unit.seconds").is_file())

    def test_duplicate_lane_start_is_rejected_before_replacing_its_log(self):
        result = self.run_library("""
ci_parallel_start frontend-unit printf 'original lane output'
if ci_parallel_start frontend-unit printf 'replacement output'; then duplicate=0; else duplicate=$?; fi
ci_parallel_wait
exit "$duplicate"
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Duplicate parallel lane name", result.stderr)
        self.assertEqual(len(self.receipt()["lanes"]), 1)
        self.assertEqual((self.root / "temp/logs/frontend-unit.log").read_text(), "original lane output")
        self.assertEqual(self.receipt()["lanes"][0]["exitCode"], 0)

    def test_unknown_lane_name_is_rejected(self):
        result = self.run_library("ci_parallel_start unexpected true\nci_parallel_wait\n")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.output.exists())

    def test_missing_selected_child_is_rejected(self):
        result = self.run_library("ci_parallel_start frontend-unit true\nci_parallel_wait\n",
                                  flags=("FRONTEND_UNIT", "FRONTEND_PLAYWRIGHT"))
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.output.exists())

    def test_missing_completion_sidecar_is_rejected(self):
        result = self.run_library("""
ci_parallel_start frontend-unit true
wait "${CI_PARALLEL_PIDS[0]}"
rm "$CI_PARALLEL_EVIDENCE_DIR/frontend-unit.end.json"
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.output.exists())

    def test_malformed_completion_sidecar_is_rejected(self):
        result = self.run_library("""
ci_parallel_start frontend-unit true
wait "${CI_PARALLEL_PIDS[0]}"
printf '{"name":' > "$CI_PARALLEL_EVIDENCE_DIR/frontend-unit.end.json"
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.output.exists())

    def test_sidecar_status_must_match_observed_child_exit(self):
        result = self.run_library("""
ci_parallel_start frontend-unit true
wait "${CI_PARALLEL_PIDS[0]}"
python3 - "$CI_PARALLEL_EVIDENCE_DIR/frontend-unit.end.json" <<'PY'
import json, pathlib, sys
path = pathlib.Path(sys.argv[1]); value = json.loads(path.read_text())
value['exitCode'] = 1; path.write_text(json.dumps(value))
PY
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.output.exists())

    def test_failed_publication_fails_the_lane_gate_without_overwriting(self):
        result = self.run_library("""
lane() { printf reserved > artifacts/frontend-execution/lanes.json; }
ci_parallel_start frontend-unit lane
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.output.read_text(), "reserved")
        self.assertFalse(list(self.output.parent.glob(".lane-*.tmp")))

    def test_stale_public_receipt_prevents_a_second_execution(self):
        before = self.successful_lane()
        result = self.run_library("lane() { touch unexpectedly-ran; }\nci_parallel_start frontend-unit lane\nci_parallel_wait\n")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.receipt(), before)
        self.assertFalse((self.root / "unexpectedly-ran").exists())

    def test_writer_failure_preserves_original_nonzero_child_status(self):
        result = self.run_library("""
lane() { printf '{}' > "$CI_PARALLEL_EVIDENCE_DIR/frontend-unit.end.json"; return 23; }
ci_parallel_start frontend-unit lane
if wait "${CI_PARALLEL_PIDS[0]}"; then observed=0; else observed=$?; fi
printf '%s' "$observed" > observed.txt
ci_parallel_wait
""")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((self.root / "observed.txt").read_text(), "23")
        self.assertFalse(self.output.exists())

    def test_validator_binds_source_run_attempt_job_and_exact_flags(self):
        self.successful_lane()
        for key, value in (("GITHUB_SHA", "0" * 40), ("GITHUB_RUN_ID", "900002"),
                           ("GITHUB_RUN_ATTEMPT", "3"), ("GITHUB_JOB", "other-job"),
                           ("FRONTEND_PLAYWRIGHT", "true")):
            with self.subTest(key=key):
                environment = {**self.environment, key: value}
                result = self.validate(environment=environment)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(result.stdout, "")

    def test_validator_rejects_unknown_duplicate_unbounded_and_missing_data(self):
        good = self.successful_lane()
        variants = [
            json.dumps({**good, "command": "must not be published"}),
            json.dumps({**good, "lanes": []}),
            json.dumps({**good, "lanes": good["lanes"] * 2}),
            json.dumps({**good, "lanes": [{**good["lanes"][0], "exitCode": True}]}),
            json.dumps({**good, "lanes": [{**good["lanes"][0], "durationMs": -1}]}),
            json.dumps({**good, "lanes": [{**good["lanes"][0], "startedAtUtc": "yesterday"}]}),
            '{"schemaVersion":1,"schemaVersion":1}', " " * 16385, "[" * 2000 + "]" * 2000,
        ]
        for value in variants:
            with self.subTest(value=value[:100]):
                self.output.write_text(value)
                result = self.validate()
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(result.stdout, "")
                self.assertEqual(result.stderr, "Frontend lane execution evidence validation failed.\n")

    def test_validator_does_not_follow_symlink_or_block_on_fifo(self):
        good = self.successful_lane()
        saved = self.root / "saved.json"
        saved.write_text(json.dumps(good))
        self.output.unlink()
        self.output.symlink_to(saved)
        self.assertNotEqual(self.validate().returncode, 0)
        self.output.unlink()
        os.mkfifo(self.output)
        self.assertNotEqual(self.validate().returncode, 0)

    def test_existing_browser_receipt_is_allowed_and_untouched(self):
        self.output.parent.mkdir(parents=True)
        other = self.output.parent / "observation.json"
        other.write_text("synthetic unrelated owner receipt\n")
        self.successful_lane()
        self.assertEqual(other.read_text(), "synthetic unrelated owner receipt\n")


if __name__ == "__main__":
    unittest.main()
