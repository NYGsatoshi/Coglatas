"""Exercise queue attribution and cost accounting with synthetic GitHub records."""

import copy
import importlib.util
import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlsplit

from merge_queue_metrics import analyze, render_markdown
from merge_queue_monitoring import assess


FIXTURES = Path(__file__).with_name("fixtures") / "merge-queue"
GROUP_SHA = "c" * 40
CLI = Path(__file__).with_name("collect-merge-queue-metrics.py")
SPEC = importlib.util.spec_from_file_location("queue_capture", CLI)
capture = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(capture)


def fixture(name="landed"):
    return json.loads((FIXTURES / f"{name}.json").read_text(encoding="utf-8"))


def find_group(report, sha=GROUP_SHA):
    return next(group for group in report["groups"] if group["head_sha"] == sha)


def add_rerun(snapshot, conclusion="success", start="04:01:30", end="04:02:00"):
    """Only security is rerun, leaving earlier successful jobs effective."""
    original = snapshot["runs"][0]
    retry = {
        **original,
        "run_attempt": 2,
        "run_started_at": f"2026-12-01T{start}Z",
        "updated_at": f"2026-12-01T{end}Z",
        "conclusion": conclusion,
    }
    snapshot["runs"].append(retry)
    job = copy.deepcopy(snapshot["jobs"][2])
    job.update(
        id=1202,
        run_attempt=2,
        started_at=f"2026-12-01T{start}Z",
        completed_at=f"2026-12-01T{end}Z",
        conclusion=conclusion,
        html_url="https://github.com/example/merge-queue/actions/runs/100/job/1202",
        check_run_url="https://api.github.com/repos/example/merge-queue/check-runs/1202",
    )
    job["steps"] = []
    snapshot["jobs"].append(job)
    check = copy.deepcopy(snapshot["check_runs"][2])
    check.update(
        id=1202,
        started_at=job["started_at"],
        completed_at=job["completed_at"],
        conclusion=conclusion,
        html_url=job["html_url"],
        details_url=job["html_url"],
    )
    snapshot["check_runs"].append(check)


def add_execution(snapshot, *, job_id, event, start, end, labels=None):
    run_id = job_id + 1000
    run = {
        "id": run_id,
        "run_attempt": 1,
        "check_suite_id": run_id,
        "path": ".github/workflows/extra.yml",
        "name": "Extra execution",
        "event": event,
        "head_sha": "e" * 40,
        "head_branch": "main" if event == "push" else "fixture-pr",
        "created_at": start,
        "run_started_at": start,
        "updated_at": end,
        "status": "completed" if end else "in_progress",
        "conclusion": "success" if end else None,
        "pull_requests": [{"number": 21, "base": {"ref": "main"}}] if event == "pull_request" else [],
    }
    snapshot["runs"].append(run)
    snapshot["jobs"].append({
        "id": job_id,
        "run_id": run_id,
        "run_attempt": 1,
        "name": "Extra execution",
        "head_sha": run["head_sha"],
        "status": run["status"],
        "conclusion": run["conclusion"],
        "started_at": start,
        "completed_at": end,
        "labels": labels or ["ubuntu-24.04"],
        "steps": [],
    })


class QueueMetricsTests(unittest.TestCase):
    def setUp(self):
        self.snapshot = fixture()

    def test_one_landing_has_hand_calculated_metrics(self):
        report = analyze(self.snapshot)
        metrics = report["metrics"]
        group = find_group(report)
        episode = report["episodes"][0]

        self.assertEqual(group["status"], "green")
        self.assertEqual(group["time_to_green_seconds"], 60)
        self.assertEqual(len(group["checks"]), 6)
        self.assertTrue(all(check["conclusion"] == "success" for check in group["checks"]))
        self.assertEqual(episode["pr_head_sha"], "a" * 40)
        self.assertEqual(episode["landed_sha"], GROUP_SHA)
        self.assertEqual(episode["queue_wait_seconds"], 10)
        self.assertEqual(episode["time_to_land_seconds"], 80)
        self.assertEqual(metrics["landed_prs"], 1)
        self.assertEqual(metrics["throughput_per_hour"], 1)
        self.assertEqual(metrics["time_to_green_seconds"], {"count": 1, "excluded": 0, "method": "nearest-rank", "p50": 60, "p95": 60})
        self.assertEqual(report["runner_usage"]["total_minutes"], 1)

    def test_duplicate_api_pages_do_not_duplicate_cost_or_landings(self):
        expected = analyze(self.snapshot)
        for key in ("runs", "jobs", "check_runs", "pull_requests", "timeline", "commit_pulls"):
            self.snapshot[key] += copy.deepcopy(self.snapshot[key])
        actual = analyze(self.snapshot)
        self.assertEqual(actual["metrics"], expected["metrics"])
        self.assertEqual(actual["runner_usage"]["total_minutes"], 1)
        self.assertEqual(len(actual["episodes"]), 1)

    def test_two_concurrent_groups_remain_distinct(self):
        second = fixture()
        second_sha = "d" * 40
        for run in second["runs"]:
            run["id"] += 1000
            run["check_suite_id"] += 1000
            run["head_sha"] = second_sha
            run["head_branch"] = run["head_branch"].replace("pr-11-", "pr-12-")
        for job in second["jobs"]:
            job["id"] += 1000
            job["run_id"] += 1000
            job["head_sha"] = second_sha
            job["check_run_url"] = f"https://api.github.com/repos/example/merge-queue/check-runs/{job['id']}"
        for check in second["check_runs"]:
            check["id"] += 1000
            check["check_suite"]["id"] += 1000
            check["head_sha"] = second_sha
        second["pull_requests"][0].update(number=12, merge_commit_sha=second_sha)
        for event in second["timeline"]:
            event["pr_number"] = 12
            event["id"] += 1000
            if event["commit_id"]:
                event["commit_id"] = second_sha
        second["commit_pulls"] = [{"head_sha": second_sha, "pr_numbers": [12]}]
        self.snapshot["workflow_jobs"][second_sha] = copy.deepcopy(self.snapshot["workflow_jobs"][GROUP_SHA])
        second["jobs"][-1]["completed_at"] = "2026-12-01T04:02:10Z"
        second["check_runs"][-1]["completed_at"] = "2026-12-01T04:02:10Z"
        second["runs"][-1]["updated_at"] = "2026-12-01T04:02:10Z"
        second["pull_requests"][0]["merged_at"] = "2026-12-01T04:02:20Z"
        second["timeline"][1]["created_at"] = "2026-12-01T04:02:19Z"
        second["timeline"][2]["created_at"] = "2026-12-01T04:02:20Z"
        for key in ("runs", "jobs", "check_runs", "pull_requests", "timeline", "commit_pulls"):
            self.snapshot[key].extend(second[key])

        report = analyze(self.snapshot)
        self.assertEqual(report["metrics"]["group_count"], 2)
        self.assertEqual(report["metrics"]["green_groups"], 2)
        self.assertEqual(report["metrics"]["landed_prs"], 2)
        self.assertEqual(report["runner_usage"]["total_minutes"], 3)
        self.assertEqual(report["metrics"]["time_to_green_seconds"], {"count": 2, "excluded": 0, "method": "nearest-rank", "p50": 60, "p95": 120})
        self.assertEqual(report["metrics"]["time_to_land_seconds"], {"count": 2, "excluded": 0, "method": "nearest-rank", "p50": 80, "p95": 140})
        self.assertEqual({group["head_sha"] for group in report["groups"]}, {GROUP_SHA, second_sha})

    def test_failed_job_only_rerun_keeps_unaffected_successes(self):
        self.snapshot["runs"][0]["conclusion"] = "failure"
        self.snapshot["jobs"][2]["conclusion"] = "failure"
        self.snapshot["check_runs"][2]["conclusion"] = "failure"
        add_rerun(self.snapshot)
        self.snapshot["pull_requests"][0]["merged_at"] = "2026-12-01T04:02:10Z"
        self.snapshot["timeline"][1]["created_at"] = "2026-12-01T04:02:09Z"
        self.snapshot["timeline"][2]["created_at"] = "2026-12-01T04:02:10Z"
        report = analyze(self.snapshot)
        group = find_group(report)
        checks = {check["context"]: check for check in group["checks"]}

        self.assertEqual(group["status"], "green")
        self.assertEqual(group["time_to_green_seconds"], 110)
        self.assertEqual(checks["security-scan"]["run_attempt"], 2)
        self.assertEqual(checks["frontend-test"]["run_attempt"], 1)
        self.assertEqual(checks["security-scan"]["job_id"], 1202)
        self.assertEqual(report["runner_usage"]["total_minutes"], 1.5)
        self.assertEqual(report["runner_usage"]["rerun_minutes"], 0.5)
        self.assertEqual(report["metrics"]["new_candidate_shas"], 1)
        self.assertEqual(report["metrics"]["retry_attempts"], 1)
        self.assertEqual(len(group["request_instances"]), 3)
        self.assertEqual({request["run_id"] for request in group["request_instances"]}, {100, 101, 102})

    def test_latest_failed_retry_replaces_earlier_success(self):
        add_rerun(self.snapshot, conclusion="failure")
        report = analyze(self.snapshot)
        group = find_group(report)
        check = next(check for check in group["checks"] if check["context"] == "security-scan")
        self.assertEqual(group["status"], "failed")
        self.assertEqual(check["conclusion"], "failure")
        self.assertEqual(check["run_attempt"], 2)
        self.assertEqual(report["runner_usage"]["total_minutes"], 1.5)
        self.assertEqual(group["first_green_at"], "2026-12-01T04:01:10Z")
        self.assertEqual(group["time_to_green_seconds"], 60)

    def test_retry_without_job_scope_cannot_reuse_earlier_successes(self):
        for status, conclusion, expected in (
            ("completed", "failure", "unknown"),
            ("completed", "success", "unknown"),
            ("in_progress", None, "open"),
        ):
            with self.subTest(status=status, conclusion=conclusion):
                snapshot = fixture()
                add_rerun(snapshot, conclusion=conclusion)
                snapshot["runs"][-1]["status"] = status
                snapshot["jobs"] = [job for job in snapshot["jobs"] if job["run_attempt"] == 1]
                snapshot["check_runs"] = [check for check in snapshot["check_runs"] if check["id"] != 1202]
                report = analyze(snapshot)
                group = find_group(report)
                self.assertEqual(group["status"], expected)
                self.assertEqual(group["first_green_at"], "2026-12-01T04:01:10Z")
                self.assertEqual(group["time_to_green_seconds"], 60)
                self.assertFalse(report["coverage"]["complete"])
                self.assertTrue(report["coverage"]["data_errors"])
                self.assertEqual(report["runner_usage"]["total_minutes"], 1)
                affected = [check for check in group["checks"] if check["run_id"] == 100]
                self.assertEqual(len(affected), 4)
                self.assertTrue(all(check["status"] == expected and check["errors"] for check in affected))

    def test_missing_job_scope_after_window_does_not_change_past_coverage(self):
        add_rerun(self.snapshot, conclusion="failure", start="05:00:10", end="05:00:40")
        self.snapshot["jobs"] = [job for job in self.snapshot["jobs"] if job["run_attempt"] == 1]
        self.snapshot["check_runs"] = [check for check in self.snapshot["check_runs"] if check["id"] != 1202]
        report = analyze(self.snapshot)
        self.assertEqual(find_group(report)["status"], "green")
        self.assertTrue(report["coverage"]["complete"])
        self.assertEqual(report["runner_usage"]["total_minutes"], 1)

    def test_readiness_waits_for_both_job_and_check_completion(self):
        self.snapshot["jobs"][-1]["completed_at"] = "2026-12-01T04:01:11Z"
        group = find_group(analyze(self.snapshot))
        self.assertEqual(group["first_green_at"], "2026-12-01T04:01:11Z")
        self.assertEqual(group["time_to_green_seconds"], 61)

    def test_latest_gate_prerequisites_use_observed_transitive_jobs(self):
        mapping = self.snapshot["workflow_jobs"][GROUP_SHA][".github/workflows/performance-api.yml"]
        mapping.update({
            "gate": {"name": "performance-fast", "needs": ["benchmark"]},
            "benchmark": {"name": "benchmark", "needs": ["route"]},
            "route": {"name": "route", "needs": []},
        })
        gate = self.snapshot["jobs"][-1]
        for job_id, name, began, finished in (
            (2001, "route", "04:00:15", "04:00:30"),
            (2002, "benchmark", "04:00:35", "04:00:55"),
        ):
            self.snapshot["jobs"].append({
                **gate, "id": job_id, "name": name, "steps": [],
                "started_at": f"2026-12-01T{began}Z", "completed_at": f"2026-12-01T{finished}Z",
            })
        chain = analyze(self.snapshot)["bottlenecks"]["prerequisite_chains"][0]
        nodes = {node["job"]: node for node in chain["nodes"]}
        self.assertEqual(chain["context"], "performance-fast")
        self.assertEqual(nodes["benchmark"]["after_needs_completion_seconds"], 5)
        self.assertEqual(nodes["gate"]["after_needs_completion_seconds"], 5)
        self.assertEqual(nodes["route"]["job_id"], 2001)
        mapping["benchmark"]["name"] = "benchmark (${{ matrix.route }})"
        unresolved = analyze(self.snapshot)["bottlenecks"]["prerequisite_chains"][0]
        unresolved = {node["job"]: node for node in unresolved["nodes"]}
        self.assertIsNone(unresolved["benchmark"]["job_id"])
        self.assertIsNone(unresolved["gate"]["after_needs_completion_seconds"])

    def test_missing_check_suite_identity_cannot_certify_success(self):
        for run in self.snapshot["runs"]:
            run.pop("check_suite_id", None)
        for check in self.snapshot["check_runs"]:
            check["check_suite"] = {}
        group = find_group(analyze(self.snapshot))
        self.assertEqual(group["status"], "unknown")
        self.assertIsNone(group["first_green_at"])
        self.assertTrue(all(check["errors"] for check in group["checks"]))

    def test_target_branch_with_a_shared_prefix_is_excluded(self):
        for run in self.snapshot["runs"]:
            run["head_branch"] = run["head_branch"].replace("queue/main/", "queue/main/nested/")
        report = analyze(self.snapshot)
        self.assertEqual(report["metrics"]["group_count"], 0)
        self.assertEqual(report["runner_usage"]["total_minutes"], 0)

    def test_retry_after_window_does_not_rewrite_window_result(self):
        add_rerun(self.snapshot, conclusion="failure", start="05:00:10", end="05:00:40")
        report = analyze(self.snapshot)
        self.assertEqual(find_group(report)["status"], "green")
        self.assertEqual(report["runner_usage"]["total_minutes"], 1)

    def test_cancellation_counts_executed_minutes(self):
        self.snapshot["runs"][0]["conclusion"] = "cancelled"
        self.snapshot["jobs"][0]["conclusion"] = "cancelled"
        self.snapshot["check_runs"][0]["conclusion"] = "cancelled"
        self.snapshot["pull_requests"][0].update(merged_at=None, merge_commit_sha=None, state="open")
        self.snapshot["timeline"] = self.snapshot["timeline"][:2]
        report = analyze(self.snapshot)
        self.assertEqual(find_group(report)["status"], "cancelled")
        self.assertEqual(report["runner_usage"]["total_minutes"], 1)
        self.assertAlmostEqual(report["runner_usage"]["cancelled_minutes"], 1 / 6, places=6)
        self.assertEqual(report["metrics"]["landed_prs"], 0)

    def test_reenqueue_creates_two_episodes(self):
        self.snapshot["timeline"] = [
            {"pr_number": 11, "id": 501, "event": "added_to_merge_queue", "created_at": "2026-12-01T04:00:00Z"},
            {"pr_number": 11, "id": 502, "event": "removed_from_merge_queue", "created_at": "2026-12-01T04:00:05Z", "actor": {"login": "fixture-maintainer"}},
            {"pr_number": 11, "id": 503, "event": "added_to_merge_queue", "created_at": "2026-12-01T04:00:07Z"},
            {"pr_number": 11, "id": 504, "event": "removed_from_merge_queue", "created_at": "2026-12-01T04:01:19Z", "actor": {"login": "github-merge-queue[bot]"}},
            {"pr_number": 11, "id": 505, "event": "merged", "created_at": "2026-12-01T04:01:20Z", "commit_id": GROUP_SHA},
        ]
        report = analyze(self.snapshot)
        self.assertEqual(len(report["episodes"]), 2)
        landed = next(episode for episode in report["episodes"] if episode["status"] == "landed")
        self.assertEqual(landed["episode"], 2)
        self.assertEqual(landed["queue_wait_seconds"], 3)
        self.assertEqual(landed["time_to_land_seconds"], 73)
        self.assertEqual(report["metrics"]["landed_prs"], 1)

    def test_same_sha_requested_after_reenqueue_joins_the_later_episode(self):
        later = fixture()
        for run in later["runs"]:
            run["id"] += 1000
            run["check_suite_id"] += 1000
            run["html_url"] = f"https://github.com/example/merge-queue/actions/runs/{run['id']}"
            for field in ("created_at", "run_started_at", "updated_at"):
                run[field] = run[field].replace("T04:0", "T04:1")
        for job in later["jobs"]:
            job["id"] += 1000
            job["run_id"] += 1000
            job["html_url"] = f"https://github.com/example/merge-queue/actions/runs/{job['run_id']}/job/{job['id']}"
            job["check_run_url"] = f"https://api.github.com/repos/example/merge-queue/check-runs/{job['id']}"
            for field in ("started_at", "completed_at"):
                job[field] = job[field].replace("T04:0", "T04:1")
            job["steps"] = []
        for check in later["check_runs"]:
            check["id"] += 1000
            check["check_suite"]["id"] += 1000
            check["html_url"] = next(job["html_url"] for job in later["jobs"] if job["id"] == check["id"])
            check["details_url"] = check["html_url"]
            for field in ("started_at", "completed_at"):
                check[field] = check[field].replace("T04:0", "T04:1")
        for key in ("runs", "jobs", "check_runs"):
            self.snapshot[key].extend(later[key])
        self.snapshot["pull_requests"][0]["merged_at"] = "2026-12-01T04:11:20Z"
        self.snapshot["timeline"] = [
            {"pr_number": 11, "id": 501, "event": "added_to_merge_queue", "created_at": "2026-12-01T04:00:00Z"},
            {"pr_number": 11, "id": 502, "event": "removed_from_merge_queue", "created_at": "2026-12-01T04:02:00Z", "actor": {"login": "fixture-maintainer"}},
            {"pr_number": 11, "id": 503, "event": "added_to_merge_queue", "created_at": "2026-12-01T04:10:00Z"},
            {"pr_number": 11, "id": 504, "event": "removed_from_merge_queue", "created_at": "2026-12-01T04:11:19Z", "actor": {"login": "github-merge-queue[bot]"}},
            {"pr_number": 11, "id": 505, "event": "merged", "created_at": "2026-12-01T04:11:20Z", "commit_id": GROUP_SHA},
        ]
        report = analyze(self.snapshot)
        first, second = report["episodes"]
        self.assertEqual(first["status"], "removed")
        self.assertEqual(second["status"], "landed")
        self.assertEqual(first["group_shas"], [GROUP_SHA])
        self.assertEqual(second["group_shas"], [GROUP_SHA])
        self.assertEqual([first["queue_wait_seconds"], second["queue_wait_seconds"]], [10, 10])
        self.assertEqual(second["time_to_land_seconds"], 80)
        self.assertEqual(report["metrics"]["queue_wait_seconds"]["count"], 2)
        self.assertEqual(report["metrics"]["landed_prs"], 1)
        self.assertEqual(report["metrics"]["new_candidate_shas"], 1)
        self.assertEqual(report["metrics"]["retry_attempts"], 0)
        self.assertEqual(report["runner_usage"]["total_minutes"], 2)
        self.assertTrue(report["coverage"]["complete"])

    def test_duplicate_enqueue_boundaries_do_not_add_latency_samples(self):
        self.snapshot["timeline"].append({
            "pr_number": 11, "id": 599, "event": "added_to_merge_queue", "created_at": "2026-12-01T04:00:05Z",
        })
        report = analyze(self.snapshot)
        self.assertEqual(len(report["episodes"]), 2)
        self.assertTrue(all(episode["queue_wait_seconds"] is None for episode in report["episodes"]))
        self.assertTrue(all(episode["time_to_land_seconds"] is None for episode in report["episodes"]))
        self.assertEqual(report["metrics"]["queue_wait_seconds"]["count"], 0)
        self.assertEqual(report["metrics"]["queue_wait_seconds"]["excluded"], 2)
        self.assertEqual(report["metrics"]["time_to_land_seconds"]["count"], 0)
        self.assertEqual(report["metrics"]["landed_prs"], 0)
        self.assertFalse(report["coverage"]["complete"])
        self.assertTrue(report["coverage"]["data_errors"])

    def test_manual_dequeue_then_merge_is_not_queue_attributed(self):
        self.snapshot["timeline"][1]["actor"]["login"] = "fixture-maintainer"
        report = analyze(self.snapshot)
        self.assertEqual(report["metrics"]["landed_prs"], 0)

    def test_different_squash_sha_remains_visible_and_unattributed(self):
        landed_sha = "d" * 40
        self.snapshot["pull_requests"][0]["merge_commit_sha"] = landed_sha
        self.snapshot["timeline"][2]["commit_id"] = landed_sha
        report = analyze(self.snapshot)
        episode = next(episode for episode in report["episodes"] if episode["landed_at"])
        self.assertEqual(episode["landed_sha"], landed_sha)
        self.assertEqual(episode["pr_head_sha"], "a" * 40)
        self.assertEqual(episode["association_status"], "unknown")
        self.assertEqual(episode["status"], "merged_unattributed")
        self.assertEqual(report["metrics"]["landed_prs"], 0)

    def test_queue_branch_name_alone_does_not_attribute_a_pr(self):
        self.snapshot["pull_requests"] = []
        self.snapshot["timeline"] = []
        self.snapshot["commit_pulls"] = []
        report = analyze(self.snapshot)
        self.assertEqual(report["metrics"]["group_count"], 1)
        self.assertEqual(report["metrics"]["landed_prs"], 0)
        self.assertEqual(report["episodes"], [])
        self.assertEqual(report["metrics"]["unjoined_groups"], 1)

    def test_missing_enqueue_time_is_not_invented(self):
        self.snapshot["timeline"][0]["created_at"] = None
        report = analyze(self.snapshot)
        self.assertEqual(report["metrics"]["queue_wait_seconds"]["count"], 0)
        self.assertEqual(report["metrics"]["time_to_land_seconds"]["count"], 0)
        self.assertTrue(report["warnings"])
        self.assertEqual(report["episodes"][0]["status"], "merged_unattributed")

    def test_boundary_execution_is_clipped_and_split_by_event(self):
        add_execution(self.snapshot, job_id=9000, event="push", start="2026-12-01T03:59:30Z", end="2026-12-01T04:00:30Z")
        add_execution(self.snapshot, job_id=9001, event="pull_request", start="2026-12-01T04:59:30Z", end="2026-12-01T05:00:30Z", labels=["windows-2025"])
        report = analyze(self.snapshot)
        usage = report["runner_usage"]
        self.assertEqual(usage["total_minutes"], 2)
        self.assertEqual(usage["boundary_jobs"], 2)
        by_event = {entry["event"]: entry["minutes"] for entry in usage["by_event"]}
        self.assertEqual(by_event, {"merge_group": 1, "pull_request": 0.5, "push": 0.5})
        self.assertEqual(sum(entry["minutes"] for entry in usage["by_runner"]), 2)
        self.assertEqual({entry["event"] for entry in usage["by_runner"]}, {"push", "merge_group", "pull_request"})

    def test_half_open_window_excludes_touching_execution_intervals(self):
        add_execution(self.snapshot, job_id=9000, event="push", start="2026-12-01T03:59:00Z", end="2026-12-01T04:00:00Z")
        add_execution(self.snapshot, job_id=9001, event="push", start="2026-12-01T05:00:00Z", end="2026-12-01T05:01:00Z")
        report = analyze(self.snapshot)
        self.assertEqual(report["runner_usage"]["total_minutes"], 1)

    def test_group_created_at_window_end_is_excluded(self):
        for key in ("runs", "jobs", "check_runs", "pull_requests", "timeline"):
            self.snapshot[key] = json.loads(json.dumps(self.snapshot[key]).replace("T04:", "T05:"))
        report = analyze(self.snapshot)
        self.assertEqual(report["metrics"]["group_count"], 0)
        self.assertEqual(report["metrics"]["landed_prs"], 0)
        self.assertEqual(report["runner_usage"]["total_minutes"], 0)

    def test_missing_completed_time_stays_separate_from_completed_cost(self):
        add_execution(self.snapshot, job_id=9000, event="push", start="2026-12-01T04:59:00Z", end=None)
        report = analyze(self.snapshot)
        usage = report["runner_usage"]
        self.assertEqual(usage["total_minutes"], 1)
        self.assertEqual(usage["incomplete_jobs"], 1)
        self.assertEqual(usage["incomplete_lower_bound_minutes"], 1)

    def test_completed_job_missing_end_does_not_invent_elapsed_cost(self):
        self.snapshot["jobs"][0]["completed_at"] = None
        usage = analyze(self.snapshot)["runner_usage"]
        self.assertEqual(usage["incomplete_jobs"], 1)
        self.assertEqual(usage["incomplete_lower_bound_minutes"], 0)
        self.assertAlmostEqual(usage["total_minutes"], 5 / 6, places=6)

    def test_missing_started_time_is_counted_without_cost(self):
        self.snapshot["jobs"][0]["started_at"] = None
        report = analyze(self.snapshot)
        self.assertEqual(report["runner_usage"]["missing_start_jobs"], 1)
        self.assertAlmostEqual(report["runner_usage"]["total_minutes"], 5 / 6, places=6)

    def test_wrong_provenance_never_makes_a_group_green(self):
        for mismatch in ("app", "workflow", "event", "sha", "job"):
            with self.subTest(mismatch=mismatch):
                snapshot = fixture()
                if mismatch == "app":
                    snapshot["check_runs"][0]["app"]["id"] = 1
                elif mismatch == "workflow":
                    snapshot["runs"][0]["path"] = ".github/workflows/unregistered.yml"
                elif mismatch == "event":
                    snapshot["runs"][0]["event"] = "push"
                elif mismatch == "sha":
                    snapshot["check_runs"][0]["head_sha"] = "f" * 40
                else:
                    snapshot["jobs"][0]["name"] = "Unregistered job"
                self.assertNotEqual(find_group(analyze(snapshot))["status"], "green")

    def test_missing_required_check_is_visible(self):
        self.snapshot["check_runs"].pop(0)
        report = analyze(self.snapshot)
        self.assertNotEqual(find_group(report)["status"], "green")
        check = next(check for check in find_group(report)["checks"] if check["context"] == "build-test")
        self.assertTrue(check["errors"])

    def test_conflicting_check_records_disqualify_the_group(self):
        conflict = copy.deepcopy(self.snapshot["check_runs"][0])
        conflict["conclusion"] = "failure"
        self.snapshot["check_runs"].append(conflict)
        report = analyze(self.snapshot)
        self.assertNotEqual(find_group(report)["status"], "green")
        self.assertFalse(report["coverage"]["complete"])
        self.assertTrue(any("Conflicting" in warning for warning in report["warnings"]))

    def test_zero_landings_has_no_latency_population(self):
        self.snapshot["pull_requests"][0].update(merged_at=None, merge_commit_sha=None, state="open")
        self.snapshot["timeline"] = self.snapshot["timeline"][:1]
        report = analyze(self.snapshot)
        self.assertEqual(report["metrics"]["landed_prs"], 0)
        self.assertIsNone(report["metrics"]["runner_minutes_per_landed_pr"])
        self.assertEqual(report["metrics"]["time_to_land_seconds"], {"count": 0, "excluded": 1, "method": "nearest-rank", "p50": None, "p95": None})
        self.assertIn("unavailable", render_markdown(report).lower())

    def test_complete_empty_window_differs_from_failed_collection(self):
        empty = fixture("empty")
        complete = analyze(empty)
        self.assertTrue(complete["coverage"]["complete"])
        self.assertEqual(complete["metrics"]["group_count"], 0)
        self.assertEqual(complete["runner_usage"]["total_minutes"], 0)
        empty["coverage"] = {**empty["coverage"], "complete": False, "errors": [{"endpoint": "actions/runs", "status": 403}]}
        incomplete = analyze(empty)
        self.assertFalse(incomplete["coverage"]["complete"])
        self.assertNotEqual(render_markdown(complete), render_markdown(incomplete))

    def test_replay_is_deterministic_and_input_is_unmodified(self):
        original = copy.deepcopy(self.snapshot)
        first = analyze(self.snapshot)
        second = analyze(self.snapshot)
        self.assertEqual(json.dumps(first, sort_keys=True), json.dumps(second, sort_keys=True))
        self.assertEqual(render_markdown(first), render_markdown(second))
        self.assertEqual(self.snapshot, original)

    def test_api_record_order_does_not_change_report(self):
        expected = analyze(self.snapshot)
        for key in ("runs", "jobs", "check_runs", "pull_requests", "timeline", "commit_pulls"):
            self.snapshot[key].reverse()
        actual = analyze(self.snapshot)
        self.assertEqual(json.dumps(actual, sort_keys=True), json.dumps(expected, sort_keys=True))


class FakeApi:
    def __init__(self, respond):
        self.respond = respond
        self.calls = []

    def get(self, path):
        self.calls.append(path)
        return copy.deepcopy(self.respond(path))


class CaptureTests(unittest.TestCase):
    def collector(self, api):
        return capture.Collector(
            api, "example/merge-queue", "main",
            capture.timestamp("2026-12-01T04:00:00Z"),
            capture.timestamp("2026-12-01T05:00:00Z"),
            capture.timestamp("2026-12-01T03:00:00Z"),
            fixture()["registry"],
        )

    def test_pages_deduplicate_overlapping_responses(self):
        def respond(path):
            page = int(parse_qs(urlsplit(path).query)["page"][0])
            start = 0 if page == 1 else 50
            return {"total_count": 150, "jobs": [{"id": number} for number in range(start, start + 100)]}

        api = FakeApi(respond)
        collector = self.collector(api)
        records = collector.pages("repos/example/merge-queue/jobs", "jobs")
        self.assertEqual(len(records), 150)
        self.assertEqual(len(api.calls), 2)
        self.assertEqual(collector.errors, [])

    def test_pages_report_total_count_underflow(self):
        def respond(path):
            page = int(parse_qs(urlsplit(path).query)["page"][0])
            rows = [{"id": 1}, {"id": 2}] if page == 1 else []
            return {"total_count": 3, "jobs": rows}

        collector = self.collector(FakeApi(respond))
        self.assertEqual(len(collector.pages("jobs", "jobs")), 2)
        self.assertTrue(any("before total_count" in error["reason"] for error in collector.errors))

    def test_missing_total_count_marks_collection_incomplete(self):
        collector = self.collector(FakeApi(lambda _: {"jobs": [{"id": 1}]}))
        collector.pages("jobs", "jobs")
        self.assertTrue(any("total_count" in error["reason"] for error in collector.errors))

    def test_run_search_rejects_invalid_total_counts_as_partial_coverage(self):
        for total in (None, "1000", True, -1):
            with self.subTest(total=total):
                collector = self.collector(FakeApi(lambda _: {"total_count": total, "workflow_runs": []}))
                self.assertEqual(collector.runs_between(collector.start, collector.end), [])
                self.assertTrue(any("total_count" in error["reason"] for error in collector.errors))

    def test_invalid_pr_update_time_keeps_records_and_reports_partial_coverage(self):
        rows = [{"id": 1, "number": 11, "updated_at": "invalid"}]
        collector = self.collector(FakeApi(lambda _: rows))
        self.assertEqual(collector.pages("pulls", stop_updated_before=collector.start), rows)
        self.assertTrue(any("updated_at" in error["reason"] for error in collector.errors))

    def test_failure_preserves_already_collected_records(self):
        def respond(path):
            if "page=2" in path:
                raise RuntimeError("DO_NOT_CAPTURE_RESPONSE_BODY")
            return {"total_count": 101, "jobs": [{"id": number} for number in range(100)]}

        collector = self.collector(FakeApi(respond))
        self.assertEqual(len(collector.pages("jobs", "jobs")), 100)
        self.assertEqual(collector.errors[0]["reason"], "RuntimeError")
        self.assertNotIn("DO_NOT_CAPTURE_RESPONSE_BODY", json.dumps(collector.errors))

    def test_rate_limit_stops_additional_requests(self):
        def respond(path):
            raise HTTPError(path, 403, "DO_NOT_CAPTURE_RESPONSE_BODY", {}, None)

        api = FakeApi(respond)
        collector = self.collector(api)
        self.assertIsNone(collector.get("first"))
        self.assertIsNone(collector.get("second"))
        self.assertEqual(api.calls, ["first"])
        self.assertEqual(collector.errors[0]["status"], 403)
        self.assertTrue(collector.stopped)

    def test_run_search_cap_splits_the_requested_interval(self):
        def respond(path):
            created = parse_qs(urlsplit(path).query)["created"][0]
            start, end = [capture.timestamp(value) for value in created.split("..")]
            if (end - start).total_seconds() == 4:
                return {"total_count": 1000, "workflow_runs": []}
            run_id = 1 if start.second == 0 else 2
            return {"total_count": 1, "workflow_runs": [{"id": run_id}]}

        api = FakeApi(respond)
        collector = self.collector(api)
        records = collector.runs_between(capture.timestamp("2026-12-01T04:00:00Z"), capture.timestamp("2026-12-01T04:00:04Z"))
        self.assertEqual([record["id"] for record in records], [1, 2])
        self.assertEqual(len(api.calls), 3)
        self.assertEqual(collector.errors, [])

    def test_unpartitionable_search_cap_is_reported(self):
        collector = self.collector(FakeApi(lambda _: {"total_count": 1000, "workflow_runs": [{"id": 1}]}))
        records = collector.runs_between(capture.timestamp("2026-12-01T04:00:00Z"), capture.timestamp("2026-12-01T04:00:01Z"))
        self.assertEqual(records, [{"id": 1}])
        self.assertTrue(any("cap" in error["reason"] for error in collector.errors))

    def test_pull_request_run_scope_requires_the_requested_base(self):
        collector = self.collector(FakeApi(lambda _: []))
        run = {"id": 1, "event": "pull_request", "head_sha": "a" * 40, "pull_requests": [{"number": 11, "base": {"ref": "staging"}}]}
        self.assertFalse(collector.include_run(run))
        run["pull_requests"][0]["base"]["ref"] = "main"
        self.assertTrue(collector.include_run(run))
        self.assertFalse(collector.include_run({"event": "push", "head_branch": "staging"}))
        self.assertFalse(collector.include_run({"event": "merge_group", "head_branch": "gh-readonly-queue/main-other/pr-1"}))

    def test_capture_preserves_proven_pr_target_and_sanitizes_metadata(self):
        original = fixture()
        run = {**original["runs"][0], "event": "pull_request", "head_branch": "fixture-pr", "display_title": "DO_NOT_CAPTURE_TITLE"}
        run["pull_requests"] = [{"number": 11, "head": {"sha": GROUP_SHA}, "base": {"ref": "main"}}]
        job = {**original["jobs"][0], "completed_at": "2026-12-01T04:01:10Z"}
        pr = {**original["pull_requests"][0], "updated_at": "2026-12-01T04:02:00Z", "body": "DO_NOT_CAPTURE_BODY"}

        def respond(path):
            if "/actions/runs?" in path:
                return {"total_count": 1, "workflow_runs": [run]}
            if "/attempts/1/jobs?" in path:
                return {"total_count": 1, "jobs": [job]}
            if "/pulls?" in path:
                return [pr]
            if "/timeline?" in path or "/rules/branches/" in path:
                return []
            raise AssertionError(f"Unexpected endpoint {path}")

        snapshot = self.collector(FakeApi(respond)).capture()
        self.assertTrue(snapshot["coverage"]["complete"])
        self.assertEqual(snapshot["runs"][0]["pull_requests"][0]["base"]["ref"], "main")
        self.assertNotIn("DO_NOT_CAPTURE", json.dumps(snapshot))
        report = analyze(snapshot)
        self.assertEqual(report["runner_usage"]["total_minutes"], 1)
        self.assertEqual(report["runner_usage"]["unknown_base_minutes"], 0)


class CliReplayTests(unittest.TestCase):
    def replay(self, directory, source, suffix):
        json_path = directory / f"report-{suffix}.json"
        markdown_path = directory / f"report-{suffix}.md"
        result = subprocess.run(
            [sys.executable, "-B", str(CLI), "--replay", str(source), "--json-out", str(json_path), "--markdown-out", str(markdown_path)],
            capture_output=True, text=True, check=False,
        )
        return result, json_path, markdown_path

    def test_normal_entrypoint_replays_identical_json_and_markdown_bytes(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            first, first_json, first_markdown = self.replay(directory, FIXTURES / "landed.json", "first")
            second, second_json, second_markdown = self.replay(directory, FIXTURES / "landed.json", "second")
            self.assertEqual(first.returncode, 0, first.stderr)
            self.assertEqual(second.returncode, 0, second.stderr)
            self.assertEqual(first_json.read_bytes(), second_json.read_bytes())
            self.assertEqual(first_markdown.read_bytes(), second_markdown.read_bytes())
            self.assertEqual(json.loads(first_json.read_text())["metrics"]["landed_prs"], 1)

    def test_normal_entrypoint_renders_complete_empty_window(self):
        with tempfile.TemporaryDirectory() as temporary:
            result, json_path, markdown_path = self.replay(Path(temporary), FIXTURES / "empty.json", "empty")
            self.assertEqual(result.returncode, 0, result.stderr)
            report = json.loads(json_path.read_text())
            self.assertTrue(report["coverage"]["complete"])
            self.assertEqual(report["metrics"]["landed_prs"], 0)
            self.assertIsNone(report["metrics"]["runner_minutes_per_landed_pr"])
            self.assertIn("Unavailable", markdown_path.read_text())

    def test_normal_entrypoint_emits_partial_report_with_distinct_exit_code(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            source = directory / "partial.json"
            partial = fixture("empty")
            partial["coverage"].update(complete=False, errors=[{"endpoint": "actions/runs", "status": 403}])
            source.write_text(json.dumps(partial))
            result, json_path, markdown_path = self.replay(directory, source, "partial")
            self.assertEqual(result.returncode, 2, result.stderr)
            self.assertFalse(json.loads(json_path.read_text())["coverage"]["complete"])
            self.assertIn("incomplete", markdown_path.read_text())

    def test_conflicting_evidence_returns_partial_exit_code(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            source = directory / "conflict.json"
            snapshot = fixture()
            conflicting = copy.deepcopy(snapshot["check_runs"][0])
            conflicting["conclusion"] = "failure"
            snapshot["check_runs"].append(conflicting)
            source.write_text(json.dumps(snapshot))
            result, json_path, _ = self.replay(directory, source, "conflict")
            self.assertEqual(result.returncode, 2, result.stderr)
            self.assertFalse(json.loads(json_path.read_text())["coverage"]["complete"])



class MonitoringReplayTests(unittest.TestCase):
    def test_healthy_and_empty_replay(self):
        healthy = assess(fixture())
        self.assertEqual(healthy["status"], "observed_green_before_landing")
        self.assertEqual(len(healthy["landings"][0]["checks"]), 6)
        self.assertEqual(assess(fixture("empty"))["status"], "no_landing_observed")

    def test_failed_required_check_and_landing_remain_visible(self):
        snapshot = fixture()
        snapshot["runs"][0]["conclusion"] = "failure"
        snapshot["jobs"][2]["conclusion"] = "failure"
        snapshot["check_runs"][2]["conclusion"] = "failure"
        original = copy.deepcopy(snapshot)
        result = assess(snapshot)
        self.assertEqual(result["status"], "observed_non_green_landing")
        self.assertEqual(result["landings"][0]["landed_sha"], GROUP_SHA)
        self.assertEqual(result, assess(snapshot))
        self.assertEqual(snapshot, original)

    def test_failure_before_landing_cannot_reuse_first_green(self):
        snapshot = fixture()
        add_rerun(snapshot, conclusion="failure", start="04:01:11", end="04:01:19")
        self.assertEqual(find_group(analyze(snapshot))["first_green_at"], "2026-12-01T04:01:10Z")
        self.assertEqual(assess(snapshot)["status"], "observed_non_green_landing")

    def test_failure_after_landing_does_not_rewrite_past_evidence(self):
        snapshot = fixture()
        add_rerun(snapshot, conclusion="failure")
        self.assertEqual(find_group(analyze(snapshot))["status"], "failed")
        self.assertEqual(assess(snapshot)["status"], "observed_green_before_landing")

    def test_missing_or_wrong_producer_remains_an_investigation(self):
        for mismatch in ("missing", "app", "sha"):
            with self.subTest(mismatch=mismatch):
                snapshot = fixture()
                if mismatch == "missing":
                    snapshot["check_runs"].pop(0)
                elif mismatch == "app":
                    snapshot["check_runs"][0]["app"]["id"] = 1
                else:
                    snapshot["check_runs"][0]["head_sha"] = "f" * 40
                self.assertEqual(assess(snapshot)["status"], "investigation_required")

    def test_equal_timestamps_do_not_prove_ordering(self):
        snapshot = fixture()
        snapshot["jobs"][-1]["completed_at"] = snapshot["pull_requests"][0]["merged_at"]
        snapshot["check_runs"][-1]["completed_at"] = snapshot["pull_requests"][0]["merged_at"]
        self.assertEqual(assess(snapshot)["status"], "investigation_required")

    def test_different_landed_sha_remains_unattributed(self):
        snapshot = fixture()
        snapshot["pull_requests"][0]["merge_commit_sha"] = "d" * 40
        snapshot["timeline"][2]["commit_id"] = "d" * 40
        self.assertEqual(assess(snapshot)["status"], "investigation_required")

    def test_incomplete_empty_capture_is_not_healthy(self):
        snapshot = fixture("empty")
        snapshot["coverage"].update(complete=False, errors=[{"endpoint": "actions/runs", "status": 403}])
        self.assertEqual(assess(snapshot)["status"], "investigation_required")

    def test_cli_reports_distinct_incident_and_empty_exit_codes(self):
        with tempfile.TemporaryDirectory() as temporary:
            source = Path(temporary) / "incident.json"
            snapshot = fixture()
            snapshot["runs"][0]["conclusion"] = "failure"
            snapshot["jobs"][2]["conclusion"] = "failure"
            snapshot["check_runs"][2]["conclusion"] = "failure"
            source.write_text(json.dumps(snapshot), encoding="utf-8")
            entrypoint = Path(__file__).with_name("merge_queue_monitoring.py")
            for path, code, state in (
                (FIXTURES / "landed.json", 0, "observed_green_before_landing"),
                (FIXTURES / "empty.json", 0, "no_landing_observed"),
                (source, 3, "observed_non_green_landing"),
            ):
                with self.subTest(state=state):
                    result = subprocess.run(
                        [sys.executable, "-B", str(entrypoint), "--capture", str(path)],
                        capture_output=True, text=True, check=False,
                    )
                    self.assertEqual(result.returncode, code, result.stderr)
                    self.assertEqual(json.loads(result.stdout)["status"], state)


    def test_candidate_execution_preserves_landing_and_other_group_cost(self):
        snapshot = fixture()
        alternate = copy.deepcopy(snapshot["runs"][0])
        alternate.update(id=900, head_sha="d" * 40,
                         head_branch=alternate["head_branch"].replace("pr-11-", "pr-99-"))
        snapshot["runs"].append(alternate)
        job = copy.deepcopy(snapshot["jobs"][0])
        job.update(id=1900, run_id=900, head_sha="d" * 40,
                   completed_at="2026-12-01T04:01:10Z")
        snapshot["jobs"].append(job)
        # Same SHA on a Main push is separate work, not another group cost.
        add_execution(snapshot, job_id=5000, event="push",
                      start="2026-12-01T04:02:00Z", end="2026-12-01T04:03:00Z")
        snapshot["runs"][-1]["head_sha"] = GROUP_SHA
        snapshot["jobs"][-1]["head_sha"] = GROUP_SHA
        result = assess(snapshot)["candidate_execution"]
        self.assertTrue(result["binding_complete"])
        self.assertTrue(result["reconciles_collector_group_total"])
        self.assertEqual(result["collector_group_execution_minutes"], 2)
        self.assertEqual(result["by_attribution"]["exact_landing_observed"],
                         {"candidates": 1, "completed_execution_minutes": 1})
        self.assertEqual(result["by_attribution"]["no_exact_landing_observed"],
                         {"candidates": 1, "completed_execution_minutes": 1})

    def test_candidate_execution_deduplicates_repeated_pages_and_preserves_retries(self):
        snapshot = fixture()
        add_rerun(snapshot, conclusion="success")
        for key in ("runs", "jobs", "check_runs", "pull_requests", "timeline", "commit_pulls"):
            snapshot[key] += copy.deepcopy(snapshot[key])
        result = assess(snapshot)["candidate_execution"]
        self.assertTrue(result["binding_complete"])
        self.assertEqual(result["bound_group_execution_minutes"], 1.5)
        self.assertEqual(result["candidates"][0]["rerun_minutes"], 0.5)
        self.assertEqual(result["candidates"][0]["counted_jobs"], 7)

    def test_inherited_retry_jobs_are_not_counted_as_new_execution(self):
        snapshot = fixture()
        add_rerun(snapshot)
        alias = copy.deepcopy(snapshot["jobs"][0])
        alias.update(id=1200, run_attempt=2,
                     html_url="https://github.com/example/merge-queue/actions/runs/100/job/1200",
                     check_run_url="https://api.github.com/repos/example/merge-queue/check-runs/1200")
        snapshot["jobs"].append(alias)
        check = copy.deepcopy(snapshot["check_runs"][0])
        check.update(id=1200, html_url=alias["html_url"], details_url=alias["html_url"])
        snapshot["check_runs"].append(check)
        original = copy.deepcopy(snapshot)
        report = analyze(snapshot)
        usage = report["runner_usage"]
        self.assertEqual(usage["total_minutes"], 1.5)
        self.assertEqual(usage["rerun_minutes"], 0.5)
        self.assertEqual(usage["counted_jobs"], 7)
        self.assertEqual(usage["inherited_job_aliases"], [{"job_id": 1200, "original_job_id": 1100}])
        self.assertAlmostEqual(usage["inherited_minutes_excluded"], 10 / 60, places=6)
        self.assertEqual(usage["unresolved_retry_job_ids"], [])
        self.assertEqual(snapshot, original)
        candidate = assess(snapshot)["candidate_execution"]
        self.assertTrue(candidate["reconciles_collector_group_total"])
        self.assertEqual(candidate["bound_group_execution_minutes"], 1.5)
        self.assertEqual(candidate["candidates"][0]["inherited_job_aliases"], usage["inherited_job_aliases"])
        snapshot["jobs"].reverse()
        self.assertEqual(analyze(snapshot)["runner_usage"], usage)

    def test_retry_execution_aliases_resolve_to_original_across_three_attempts(self):
        snapshot = fixture()
        add_rerun(snapshot)
        first = copy.deepcopy(snapshot["jobs"][0])
        first.update(id=1200, run_attempt=2)
        second = copy.deepcopy(first)
        second.update(id=1300, run_attempt=3)
        third = copy.deepcopy(snapshot["runs"][-1])
        third.update(run_attempt=3, run_started_at="2026-12-01T04:03:00Z",
                     updated_at="2026-12-01T04:04:00Z")
        snapshot["runs"].append(third)
        snapshot["jobs"].extend([second, first])
        usage = analyze(snapshot)["runner_usage"]
        self.assertEqual(usage["inherited_job_aliases"], [
            {"job_id": 1200, "original_job_id": 1100},
            {"job_id": 1300, "original_job_id": 1100},
        ])
        self.assertEqual(usage["total_minutes"], 1.5)
        self.assertEqual(usage["rerun_minutes"], 0.5)

    def test_unmatched_retry_rows_cannot_qualify_complete_execution_accounting(self):
        for mutation in ("step", "label", "status", "time", "missing-start", "wrong-source", "duplicate"):
            with self.subTest(mutation=mutation):
                snapshot = fixture()
                add_rerun(snapshot)
                alias = copy.deepcopy(snapshot["jobs"][0])
                alias.update(id=1200, run_attempt=2)
                snapshot["jobs"].append(alias)
                if mutation == "step":
                    alias["steps"][0]["name"] = "Different operation"
                elif mutation == "label":
                    alias["labels"] = ["different-runner"]
                elif mutation == "status":
                    alias["conclusion"] = "failure"
                elif mutation == "time":
                    alias["completed_at"] = "2026-12-01T04:01:30Z"
                elif mutation == "missing-start":
                    snapshot["runs"][-1].pop("run_started_at")
                elif mutation == "wrong-source":
                    alias["head_sha"] = "f" * 40
                else:
                    snapshot["jobs"].append(dict(alias, id=1201))
                report = analyze(snapshot)
                self.assertFalse(report["coverage"]["complete"])
                self.assertTrue(report["runner_usage"]["unresolved_retry_job_ids"])
                self.assertTrue(any("unresolved retry execution provenance" in error
                                    for error in report["coverage"]["data_errors"]))
                self.assertFalse(assess(snapshot)["candidate_execution"]["binding_complete"])

    def test_matching_incomplete_retry_signatures_are_not_identity_proof(self):
        for mutation in ("missing-name", "empty-name", "missing-labels", "empty-labels",
                         "empty-label", "missing-steps", "empty-steps", "missing-number",
                         "duplicate-number", "missing-step-name", "missing-step-result",
                         "missing-step-start", "invalid-step-interval", "open-step"):
            with self.subTest(mutation=mutation):
                snapshot = fixture()
                add_rerun(snapshot)
                original = snapshot["jobs"][0]
                if mutation == "missing-name":
                    original.pop("name")
                elif mutation == "empty-name":
                    original["name"] = ""
                elif mutation == "missing-labels":
                    original.pop("labels")
                elif mutation == "empty-labels":
                    original["labels"] = []
                elif mutation == "empty-label":
                    original["labels"] = [""]
                elif mutation == "missing-steps":
                    original.pop("steps")
                elif mutation == "empty-steps":
                    original["steps"] = []
                elif mutation == "missing-number":
                    original["steps"][0].pop("number")
                elif mutation == "duplicate-number":
                    original["steps"].append(copy.deepcopy(original["steps"][0]))
                elif mutation == "missing-step-name":
                    original["steps"][0].pop("name")
                elif mutation == "missing-step-result":
                    original["steps"][0].pop("conclusion")
                elif mutation == "missing-step-start":
                    original["steps"][0].pop("started_at")
                elif mutation == "invalid-step-interval":
                    original["steps"][0]["completed_at"] = "2026-12-01T04:00:09Z"
                else:
                    original["steps"][0]["status"] = "in_progress"
                alias = copy.deepcopy(original)
                alias.update(id=1200, run_attempt=2)
                snapshot["jobs"].append(alias)
                report = analyze(snapshot)
                self.assertFalse(report["coverage"]["complete"])
                usage = report["runner_usage"]
                self.assertEqual(usage["inherited_job_aliases"], [])
                self.assertEqual(usage["unresolved_retry_job_ids"], [1200])
                self.assertEqual(usage["inherited_minutes_excluded"], 0)
                self.assertEqual(usage["rerun_minutes"], 0.5)
                self.assertFalse(assess(snapshot)["candidate_execution"]["binding_complete"])

    def test_candidate_execution_cannot_attribute_wrong_sha_or_missing_attempt(self):
        for mutation in ("sha", "attempt"):
            with self.subTest(mutation=mutation):
                snapshot = fixture()
                if mutation == "sha":
                    snapshot["jobs"][0]["head_sha"] = "e" * 40
                else:
                    snapshot["jobs"][0]["run_attempt"] = 9
                result = assess(snapshot)["candidate_execution"]
                self.assertFalse(result["binding_complete"])
                self.assertEqual(result["unbound_job_ids"], [1100])
                self.assertEqual(result["by_attribution"]["exact_landing_observed"]["candidates"], 0)
                self.assertEqual(result["by_attribution"]["unresolved"]["candidates"], 1)

    def test_candidate_execution_partial_capture_remains_unresolved(self):
        snapshot = fixture()
        snapshot["coverage"].update(complete=False, errors=[{"endpoint": "actions/runs", "status": 403}])
        result = assess(snapshot)["candidate_execution"]
        self.assertFalse(result["binding_complete"])
        self.assertEqual(result["bound_group_execution_minutes"], 1)
        self.assertEqual(result["by_attribution"]["unresolved"]["completed_execution_minutes"], 1)

    def test_candidate_execution_empty_and_incomplete_jobs_are_distinct(self):
        result = assess(fixture("empty"))["candidate_execution"]
        self.assertTrue(result["binding_complete"])
        self.assertEqual(result["candidates"], [])
        snapshot = fixture()
        add_execution(snapshot, job_id=5100, event="merge_group",
                      start="2026-12-01T04:59:30Z", end=None)
        snapshot["runs"][-1]["head_branch"] = snapshot["runs"][0]["head_branch"]
        snapshot["runs"][-1]["head_sha"] = GROUP_SHA
        snapshot["jobs"][-1]["head_sha"] = GROUP_SHA
        result = assess(snapshot)["candidate_execution"]
        self.assertEqual(result["candidates"][0]["completed_execution_minutes"], 1)
        self.assertEqual(result["candidates"][0]["incomplete_jobs"], 1)
        self.assertEqual(result["candidates"][0]["incomplete_lower_bound_minutes"], 0.5)

    def test_candidate_execution_is_window_clipped_and_does_not_infer_waste(self):
        snapshot = fixture()
        snapshot["window"]["to"] = "2026-12-01T04:00:35Z"
        result = assess(snapshot)["candidate_execution"]
        self.assertTrue(result["binding_complete"])
        self.assertAlmostEqual(result["bound_group_execution_minutes"], 25 / 60, places=6)
        self.assertEqual(result["candidates"][0]["attribution"], "no_exact_landing_observed")
        self.assertIn("not proof", result["limitation"])


class ObservedPartialRetryReplayTests(unittest.TestCase):
    """Replay selected actual API listings, not a complete live queue capture."""

    CASES = {
        46874193900: ("main", 4398, 1213, 3322, 0),
        46982883363: ("ci/mq05-observation-comparison", 2373, 920, 1182, 0),
        47039876946: ("main", 4789, 0, 3700, 1),
    }
    DIRECTORY = Path(__file__).resolve().parents[2] / "docs/verification/merge-queue-retry-accounting"
    START = "2026-12-02T11:44:36Z"
    # All completed executions used by the fixtures precede this cutoff.
    # The Security retry was observed still running; do not invent an end time
    # or assert an authenticated capture time for an elapsed lower bound.
    END = "2026-12-03T09:07:01Z"

    def read_case(self, run_id):
        payload = json.loads((self.DIRECTORY / f"run-{run_id}.json").read_text(encoding="utf-8"))
        self.assertEqual(payload["schema_version"], 1)
        self.assertEqual(payload["scope"], "SELECTED_PR_CI_ATTEMPTS_ONLY")
        self.assertEqual(payload["source_run_id"], run_id)
        self.assertEqual(payload["repository"], "Coglatate/Coglatas")
        self.assertEqual(len(payload["runs"]), 2)
        self.assertEqual(len(payload["jobs"]), 34)
        self.assertEqual(len({job["id"] for job in payload["jobs"]}), 34)
        for attempt in (1, 2):
            self.assertEqual(sum(job["run_attempt"] == attempt for job in payload["jobs"]), 17)
        self.assertTrue(all(job["run_id"] == run_id for job in payload["jobs"]))
        self.assertEqual(len({job["head_sha"] for job in payload["jobs"]}), 1)
        return payload

    def selected_snapshot(self, cases, branch):
        snapshot = fixture("empty")
        snapshot.update(repository="Coglatate/Coglatas", branch=branch,
                        window={"from": self.START, "to": self.END},
                        collector_revision="selected-pr-ci-attempt-replay", collected_at=None,
                        runs=[run for case in cases for run in case["runs"]],
                        jobs=[job for case in cases for job in case["jobs"]])
        snapshot["coverage"] = {
            "complete": True, "errors": [], "scan_from": self.START,
            "boundary_note": "Complete selected run-attempt listings only; not repository-wide capture.",
        }
        return snapshot

    def test_observed_partial_retries_count_only_real_execution(self):
        for run_id, (branch, initial, retry, duplicates, incomplete) in self.CASES.items():
            with self.subTest(run_id=run_id):
                case = self.read_case(run_id)
                self.assertEqual(case["base"], branch)
                expected = case["expected"]
                self.assertEqual((expected["original_seconds"], expected["actual_rerun_seconds"],
                                  expected["duplicate_seconds"]), (initial, retry, duplicates))
                snapshot = self.selected_snapshot([case], branch)
                original = copy.deepcopy(snapshot)
                result = analyze(snapshot)
                usage = result["runner_usage"]
                self.assertTrue(result["coverage"]["complete"], result["coverage"]["data_errors"])
                self.assertEqual(usage["inherited_job_aliases"], expected["aliases"])
                self.assertEqual(len(usage["inherited_job_aliases"]), 16)
                self.assertEqual(usage["unresolved_retry_job_ids"], [])
                self.assertAlmostEqual(usage["total_minutes"], (initial + retry) / 60, places=6)
                self.assertAlmostEqual(usage["rerun_minutes"], retry / 60, places=6)
                self.assertAlmostEqual(usage["inherited_minutes_excluded"], duplicates / 60, places=6)
                self.assertEqual(usage["counted_jobs"], 18 - incomplete)
                self.assertEqual(usage["incomplete_jobs"], incomplete)
                self.assertEqual(usage["incomplete_lower_bound_minutes"], 0)
                self.assertEqual(snapshot, original)

    def test_observed_main_scope_excludes_stacked_pr_and_keeps_real_retry(self):
        cases = [self.read_case(run_id) for run_id in self.CASES]
        snapshot = self.selected_snapshot(cases, "main")
        report = analyze(snapshot)
        usage = report["runner_usage"]
        self.assertTrue(report["coverage"]["complete"], report["coverage"]["data_errors"])
        self.assertAlmostEqual(usage["total_minutes"], 10400 / 60, places=6)
        self.assertAlmostEqual(usage["rerun_minutes"], 1213 / 60, places=6)
        self.assertAlmostEqual(usage["inherited_minutes_excluded"], 7022 / 60, places=6)
        self.assertEqual(len(usage["inherited_job_aliases"]), 32)
        self.assertEqual(usage["counted_jobs"], 35)
        self.assertEqual(usage["excluded_jobs"], 34)
        self.assertEqual(usage["incomplete_jobs"], 1)
        self.assertEqual(usage["unresolved_retry_job_ids"], [])
        self.assertIsNone(report["metrics"]["runner_minutes_per_landed_pr"])
        self.assertIn("Inherited retry rows", render_markdown(report))
        snapshot["jobs"].reverse()
        self.assertEqual(analyze(snapshot)["runner_usage"], usage)

    def test_observed_security_retry_completion_preserves_prior_capture_and_aliases(self):
        cases = [self.read_case(run_id) for run_id in self.CASES]
        original = copy.deepcopy(cases)
        security = next(case for case in cases if case["source_run_id"] == 47039876946)
        delta = json.loads((self.DIRECTORY / "run-47039876946-completed.json").read_text(encoding="utf-8"))
        self.assertEqual(delta["schema_version"], 1)
        self.assertEqual(delta["scope"], "COMPLETION_DELTA_FOR_SELECTED_PR_CI_ATTEMPT")
        self.assertEqual(delta["source_run_id"], 47039876946)
        self.assertEqual(delta["base_fixture_blob"], "2e2222832f8af97654ed1e63ea70231cadf84682")
        self.assertEqual(delta["unchanged_attempt2_jobs"], 16)
        self.assertEqual(delta["expected"], {
            "actual_rerun_seconds": 1508, "completed_seconds": 6297, "duplicate_seconds": 3700,
        })
        before_run = security["runs"][1]
        after_run = delta["run"]
        self.assertEqual(before_run["status"], "in_progress")
        self.assertEqual((after_run["status"], after_run["conclusion"]), ("completed", "success"))
        stable_run_fields = set(before_run) - {"status", "conclusion", "updated_at"}
        self.assertEqual({key: before_run[key] for key in stable_run_fields},
                         {key: after_run[key] for key in stable_run_fields})
        before_job = next(job for job in security["jobs"] if job["id"] == 144133335733)
        after_job = delta["job"]
        self.assertEqual((before_job["status"], before_job["completed_at"]), ("in_progress", None))
        self.assertEqual((after_job["status"], after_job["conclusion"]), ("completed", "success"))
        for key in ("id", "run_id", "run_attempt", "name", "head_sha", "started_at", "labels",
                    "html_url", "check_run_url"):
            self.assertEqual(before_job[key], after_job[key])
        snapshot = self.selected_snapshot(cases, "main")
        snapshot["window"]["to"] = "2026-12-03T09:26:47Z"
        snapshot["runs"] = [after_run if run["id"] == 47039876946 and run["run_attempt"] == 2
                            else run for run in snapshot["runs"]]
        snapshot["jobs"] = [after_job if job["id"] == before_job["id"] else job
                            for job in snapshot["jobs"]]
        report = analyze(snapshot)
        usage = report["runner_usage"]
        self.assertTrue(report["coverage"]["complete"], report["coverage"]["data_errors"])
        self.assertAlmostEqual(usage["total_minutes"], 11908 / 60, places=6)
        self.assertAlmostEqual(usage["rerun_minutes"], 2721 / 60, places=6)
        self.assertAlmostEqual(usage["inherited_minutes_excluded"], 7022 / 60, places=6)
        self.assertEqual(len(usage["inherited_job_aliases"]), 32)
        self.assertEqual(usage["counted_jobs"], 36)
        self.assertEqual(usage["incomplete_jobs"], 0)
        self.assertEqual(usage["unresolved_retry_job_ids"], [])
        self.assertEqual(cases, original)

    def test_observed_alias_with_changed_step_is_not_silently_excluded_as_verified(self):
        case = self.read_case(46874193900)
        alias_id = next(row["job_id"] for row in case["expected"]["aliases"]
                        if next(job for job in case["jobs"] if job["id"] == row["job_id"])["steps"])
        snapshot = self.selected_snapshot([case], "main")
        alias = next(job for job in snapshot["jobs"] if job["id"] == alias_id)
        alias["steps"][0]["name"] = "Synthetic different step"
        report = analyze(snapshot)
        self.assertFalse(report["coverage"]["complete"])
        self.assertEqual(report["runner_usage"]["unresolved_retry_job_ids"], [alias_id])
        self.assertEqual(len(report["runner_usage"]["inherited_job_aliases"]), 15)


if __name__ == "__main__":
    unittest.main()
